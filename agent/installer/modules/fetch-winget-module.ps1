# Fetches the Microsoft.WinGet.Client PowerShell module pinned in VERSIONS.json from the PowerShell Gallery, checks the
# nupkg's sha256 BEFORE extracting anything (a different file = stop), and extracts the module (without NuGet's own
# metadata) into installer\modules\Microsoft.WinGet.Client\<version>\, where build.ps1 / build.sh copy it into dist\<version>\modules\
# (install.ps1 installs it from there) and the MSI picks it up. Runs in Windows PowerShell 5.1 or PowerShell 7, on any OS.
#   ./installer/modules/fetch-winget-module.ps1            (prints the module folder)
[CmdletBinding()]
param([string] $OutDir = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$pins = Get-Content -Raw (Join-Path $PSScriptRoot 'VERSIONS.json') | ConvertFrom-Json
$pin = $pins.'Microsoft.WinGet.Client'
if ($pin.version -notmatch '^[0-9]+(\.[0-9]+){1,3}$') { throw "VERSIONS.json: bad Microsoft.WinGet.Client version '$($pin.version)'" }
if ($pin.nupkg_sha256 -notmatch '^[0-9a-f]{64}$') { throw 'VERSIONS.json: nupkg_sha256 must be 64 lower-case hex characters' }
$target = Join-Path (Join-Path $OutDir 'Microsoft.WinGet.Client') $pin.version
$nupkg = Join-Path $OutDir ("Microsoft.WinGet.Client.$($pin.version).nupkg")
# A folder from an earlier run is never trusted: it is extracted again from a checked nupkg (or not there at all).
if (Test-Path $target) { Remove-Item -Recurse -Force $target }

if (-not (Test-Path $nupkg) -or ((Get-FileHash -Algorithm SHA256 $nupkg).Hash.ToLowerInvariant() -ne $pin.nupkg_sha256)) {
    Write-Host "Downloading $($pin.url)"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -UseBasicParsing -Uri $pin.url -OutFile $nupkg
}
$actual = (Get-FileHash -Algorithm SHA256 $nupkg).Hash.ToLowerInvariant()
if ($actual -ne $pin.nupkg_sha256) {
    Remove-Item -Force $nupkg
    throw "Microsoft.WinGet.Client $($pin.version): the nupkg has sha256 $actual, VERSIONS.json pins $($pin.nupkg_sha256). Not extracted."
}

New-Item -ItemType Directory -Force -Path $target | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($nupkg, $target)
# NuGet's packaging files are not part of the module.
foreach ($meta in '_rels', 'package', '[Content_Types].xml', 'Microsoft.WinGet.Client.nuspec') {
    $p = Join-Path $target $meta
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force }
}
if (-not (Test-Path (Join-Path $target 'Microsoft.WinGet.Client.psd1'))) { throw "Microsoft.WinGet.Client.psd1 is missing from the extracted module in $target" }
Write-Host "Microsoft.WinGet.Client $($pin.version) (nupkg sha256 $actual) extracted to $target"
$target
