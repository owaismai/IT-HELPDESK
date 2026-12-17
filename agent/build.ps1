# Builds the Windows agent (itcc-agent.exe), host (itcc-host.exe) and per-user helper (itcc-helper.exe) as self-contained
# single files into dist\<version>\ with the installer scripts and SHA256SUMS (same output as build.sh). Needs the .NET 10 SDK; installs nothing.
#   -Version <v>   build this version instead of Directory.Build.props' (CI: the e2e self-update test's next build, same source)
#   -OutRoot <dir> write <dir>\<version>\ instead of dist\<version>\
#   -NoPwsh        leave out the private PowerShell 7 (pwsh\): a build that is only uploaded for a self-update, which swaps the three
#                  programs and never touches C:\Program Files\ITCC\pwsh (CI's e2e "next" build)
# When ITCC_SIGN_PFX_BASE64 and ITCC_SIGN_PFX_PASSWORD are set, the three programs are code-signed (signtool, SHA-256, RFC 3161
# timestamp) before SHA256SUMS is written; otherwise one notice and they stay unsigned (installer/sign.ps1).
param([string] $Version, [string] $OutRoot = 'dist', [switch] $NoPwsh)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
. (Join-Path $PSScriptRoot 'installer/sign.ps1')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$version = if ($Version) { $Version } else { ([xml](Get-Content -Raw 'Directory.Build.props')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1 }
if (-not $version) { throw 'no <Version> in Directory.Build.props' }
if ($version -notmatch '^[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,6}$') { throw "version '$version' is not plain major.minor.patch" }
$out = Join-Path $OutRoot $version
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force -Path $out | Out-Null
foreach ($project in 'Itcc.Agent', 'Itcc.Host', 'Itcc.Helper') {
    $tmp = Join-Path $out ".publish-$project"
    dotnet publish "src/$project/$project.csproj" -c Release -r win-x64 --self-contained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=false -p:EnableCompressionInSingleFile=true `
        -p:PublishTrimmed=true -p:TrimMode=partial -p:_SuppressWinFormsTrimError=true -p:BuiltInComInteropSupport=true `
        -p:JsonSerializerIsReflectionEnabledByDefault=true -p:SuppressTrimAnalysisWarnings=true `
        -p:DebugType=none "-p:Version=$version" -o $tmp --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed" }
    Copy-Item (Join-Path $tmp '*.exe') $out
    Remove-Item -Recurse -Force $tmp
    # No framework COM interface may be cut short by the trimmer (11 Dec 2026: agents 0.6.0 and 0.6.1 crashed that way).
    $linked = Get-ChildItem "src/$project/obj/Release" -Directory -Filter 'net10.0*' | ForEach-Object { Join-Path $_.FullName 'win-x64/linked' } |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    dotnet run --project build/TrimComCheck -c Release -- $linked
    if ($LASTEXITCODE -ne 0) { throw "TrimComCheck $project failed" }
}
# The Mikroserv IT Support setup (10 Dec 2026; .NET Framework 4.8, about 100 KB), for the server named by ITCC_SETUP_SERVER.
$setupServer = if ($env:ITCC_SETUP_SERVER) { $env:ITCC_SETUP_SERVER } else { 'https://itcc.vcom.co.za' }
$tmp = Join-Path $out '.publish-setup'
dotnet build 'src/Itcc.Setup/Itcc.Setup.csproj' -c Release "-p:SetupServer=$setupServer" -p:DebugType=none -o $tmp --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet build Itcc.Setup failed' }
Copy-Item (Join-Path $tmp 'mikroserv-setup.exe') $out
Remove-Item -Recurse -Force $tmp
$null = Invoke-ItccSign -Files (Join-Path $out 'itcc-agent.exe'), (Join-Path $out 'itcc-host.exe'), (Join-Path $out 'itcc-helper.exe'), (Join-Path $out 'mikroserv-setup.exe') -What 'agent programs'
Copy-Item 'installer/install.ps1', 'installer/uninstall.ps1' $out
# The Microsoft.WinGet.Client module (pinned in installer/modules/VERSIONS.json), when installer/modules/fetch-winget-module.ps1
# has fetched it: install.ps1 installs it from dist\<version>\modules\. CI always fetches it; a local build may go without.
$moduleVersion = (Get-Content -Raw 'installer/modules/VERSIONS.json' | ConvertFrom-Json).'Microsoft.WinGet.Client'.version
$moduleSource = Join-Path 'installer/modules/Microsoft.WinGet.Client' $moduleVersion
if (Test-Path $moduleSource) {
    $moduleTarget = Join-Path $out 'modules/Microsoft.WinGet.Client'
    New-Item -ItemType Directory -Force -Path $moduleTarget | Out-Null
    Copy-Item -Recurse $moduleSource $moduleTarget
    Copy-Item 'installer/modules/VERSIONS.json' (Join-Path $out 'modules')
} else {
    Write-Warning "Microsoft.WinGet.Client $moduleVersion not fetched (installer/modules/fetch-winget-module.ps1); dist has no modules\"
}
# The private PowerShell 7 (pinned in installer/modules/VERSIONS.json, backlog 2.10), when installer/modules/fetch-pwsh.ps1 has fetched
# it: dist\<version>\pwsh\ (install.ps1 installs it as C:\Program Files\ITCC\pwsh\; the MSI takes it from installer/modules/pwsh).
$pwshVersion = (Get-Content -Raw 'installer/modules/VERSIONS.json' | ConvertFrom-Json).'PowerShell'.version
$pwshSource = Join-Path 'installer/modules/pwsh' $pwshVersion
if ($NoPwsh) {
    Write-Host "PowerShell 7 left out (-NoPwsh)"
} elseif (Test-Path (Join-Path $pwshSource 'pwsh.exe')) {
    Copy-Item -Recurse $pwshSource (Join-Path $out 'pwsh')
} else {
    Write-Warning "PowerShell $pwshVersion not fetched (installer/modules/fetch-pwsh.ps1); dist has no pwsh\ (runtime pwsh7 tools will fail runtime_missing)"
}
$lines = foreach ($f in 'itcc-agent.exe', 'itcc-host.exe', 'itcc-helper.exe', 'mikroserv-setup.exe', 'install.ps1', 'uninstall.ps1') {
    '{0}  {1}' -f (Get-FileHash -Algorithm SHA256 (Join-Path $out $f)).Hash.ToLowerInvariant(), $f
}
$root = (Resolve-Path $out).Path
foreach ($bundle in 'modules', 'pwsh') {
    if (-not (Test-Path (Join-Path $out $bundle))) { continue }
    $bundleFiles = Get-ChildItem -Recurse -File (Join-Path $out $bundle) |
        ForEach-Object { $_.FullName.Substring($root.Length + 1).Replace('\', '/') } | Sort-Object -CaseSensitive
    $lines = @($lines) + @(foreach ($rel in $bundleFiles) { '{0}  {1}' -f (Get-FileHash -Algorithm SHA256 (Join-Path $root $rel)).Hash.ToLowerInvariant(), $rel })
}
[IO.File]::WriteAllText((Join-Path (Resolve-Path $out) 'SHA256SUMS'), (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
Write-Host "Built ITCC agent $version in $out"
Get-ChildItem $out | Format-Table Name, Length
Get-Content (Join-Path $out 'SHA256SUMS') | Where-Object { $_ -notmatch '  pwsh/' }
$pwshLines = @(Get-Content (Join-Path $out 'SHA256SUMS') | Where-Object { $_ -match '  pwsh/' }).Count
if ($pwshLines) { Write-Host "(+ $pwshLines PowerShell 7 files under pwsh/ in SHA256SUMS)" }
