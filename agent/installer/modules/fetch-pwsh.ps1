# Fetches the private PowerShell 7 pinned in VERSIONS.json ("PowerShell": Microsoft's portable win-x64 zip from the PowerShell GitHub
# release), checks the zip's size and sha256 BEFORE extracting anything (a different file = stop), and extracts it into
# installer\modules\pwsh\<version>\, where build.ps1 / build.sh copy it into dist\<version>\pwsh\ (install.ps1 installs it from there)
# and the MSI picks it up: C:\Program Files\ITCC\pwsh\ on the PC, where the runtime pwsh7 tools run (backlog 2.10: the WinGet module
# works as SYSTEM only in PowerShell 7). On Windows it also checks that pwsh.exe carries a valid Microsoft Authenticode signature.
# Runs in Windows PowerShell 5.1 or PowerShell 7, on any OS.
#   ./installer/modules/fetch-pwsh.ps1            (prints the extracted folder)
[CmdletBinding()]
param([string] $OutDir = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$pins = Get-Content -Raw (Join-Path $PSScriptRoot 'VERSIONS.json') | ConvertFrom-Json
$pin = $pins.'PowerShell'
if ($pin.version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw "VERSIONS.json: bad PowerShell version '$($pin.version)'" }
if ($pin.zip_sha256 -notmatch '^[0-9a-f]{64}$') { throw 'VERSIONS.json: PowerShell zip_sha256 must be 64 lower-case hex characters' }
if (-not ($pin.zip_size -gt 0)) { throw 'VERSIONS.json: PowerShell zip_size must be the zip size in bytes' }
if ($pin.url -notmatch '^https://github\.com/PowerShell/PowerShell/releases/download/v[0-9.]+/PowerShell-[0-9.]+-win-x64\.zip$') { throw "VERSIONS.json: PowerShell url '$($pin.url)' is not Microsoft's release zip" }
$target = Join-Path (Join-Path $OutDir 'pwsh') $pin.version
$zip = Join-Path $OutDir ("PowerShell-$($pin.version)-win-x64.zip")
# A folder from an earlier run is never trusted: it is extracted again from a checked zip (or not there at all).
if (Test-Path $target) { Remove-Item -Recurse -Force $target }

function Get-Sha256([string] $Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }
if (-not (Test-Path $zip) -or (Get-Item $zip).Length -ne $pin.zip_size -or (Get-Sha256 $zip) -ne $pin.zip_sha256) {
    Write-Host "Downloading $($pin.url)"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $ProgressPreference = 'SilentlyContinue'          # Invoke-WebRequest's progress bar makes a 100 MB download many times slower
    Invoke-WebRequest -UseBasicParsing -Uri $pin.url -OutFile $zip
}
$size = (Get-Item $zip).Length
$actual = Get-Sha256 $zip
if ($size -ne $pin.zip_size -or $actual -ne $pin.zip_sha256) {
    Remove-Item -Force $zip
    throw "PowerShell $($pin.version): the zip has $size bytes and sha256 $actual, VERSIONS.json pins $($pin.zip_size) bytes and $($pin.zip_sha256). Not extracted."
}

New-Item -ItemType Directory -Force -Path $target | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $target)
foreach ($f in 'pwsh.exe', 'pwsh.dll', 'System.Management.Automation.dll', 'hostfxr.dll') {
    if (-not (Test-Path (Join-Path $target $f))) { throw "$f is missing from the extracted PowerShell in $target" }
}
$onWindows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
if ($onWindows) {
    $sig = Get-AuthenticodeSignature -FilePath (Join-Path $target 'pwsh.exe')
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw "pwsh.exe in $target has no valid Microsoft signature ($($sig.Status), $($sig.SignerCertificate.Subject))"
    }
    $fileVersion = (Get-Item (Join-Path $target 'pwsh.dll')).VersionInfo.ProductVersion
    if ($fileVersion -notmatch ('^' + [regex]::Escape($pin.version) + '([^0-9.]|$)')) { throw "pwsh.dll says version '$fileVersion', VERSIONS.json pins $($pin.version)" }
}
$count = @(Get-ChildItem -Recurse -File $target).Count
Write-Host "PowerShell $($pin.version) (zip sha256 $actual, $size bytes) extracted to $target ($count files)"
$target
