# Manual technician install of the ITCC agent on one Windows PC (the test VM first): files (agent, host and the per-user
# helper), folder permissions, the private PowerShell 7 (C:\Program Files\ITCC\pwsh) with the bundled Microsoft.WinGet.Client
# module (C:\Program Files\ITCC\modules; backlog 2.10: the winget tools run there as SYSTEM), enrolment with a one-time code, and the
# "ITCC Host" service that runs the agent. Run in an elevated Windows PowerShell 5.1 from the folder build.sh/build.ps1 made
# (dist\<version>\):  .\install.ps1 -Server https://itcc.example -Code ABCD-EFGH [-Env prod] [-Key tpm]
# -Key tpm keeps the device key in the TPM (falls back to DPAPI, and says so, when the PC has no usable TPM); default DPAPI.
# The MSI (ITCC-Setup-<version>.msi, installer\wix) does the same; this script stays for the test VM and for debugging.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Server,
    [Parameter(Mandatory = $true)] [string] $Code,
    [ValidateSet('prod', 'staging', 'dev')] [string] $Env = 'prod',
    [ValidateSet('', 'dpapi', 'tpm')] [string] $Key = '',
    [string] $SourceDir = $PSScriptRoot
)
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 can leave $PSScriptRoot empty in a param() default (seen on the Windows test PC with -File, 15 Nov 2026).
if (-not $SourceDir) { $SourceDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
$ServiceName = 'ITCC Host'
$ProgramDir = Join-Path $env:ProgramFiles 'ITCC'
$DataDir = Join-Path $env:ProgramData 'ITCC'
# Well-known SIDs, so the permissions work on any Windows language: SYSTEM, Administrators, Users.
$System = '*S-1-5-18'; $Admins = '*S-1-5-32-544'; $Users = '*S-1-5-32-545'

function Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Run($exe, [string[]] $arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe $($arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this in an elevated (Administrator) PowerShell.' }
if (-not $Server.StartsWith('https://') -and $Env -ne 'dev') { throw '-Server must be an https:// address (plain http only with -Env dev).' }

$agentSource = Join-Path $SourceDir 'itcc-agent.exe'
$hostSource = Join-Path $SourceDir 'itcc-host.exe'
$helperSource = Join-Path $SourceDir 'itcc-helper.exe'
foreach ($f in $agentSource, $hostSource, $helperSource) { if (-not (Test-Path $f)) { throw "$f is missing: run this from the build folder (dist\<version>)." } }

Step 'Checking the files against SHA256SUMS'
$sums = Join-Path $SourceDir 'SHA256SUMS'
if (Test-Path $sums) {
    foreach ($line in Get-Content $sums) {
        if ($line -notmatch '^([0-9a-f]{64})\s+(\S+)$') { continue }
        $actual = (Get-FileHash -Algorithm SHA256 (Join-Path $SourceDir $Matches[2])).Hash.ToLowerInvariant()
        if ($actual -ne $Matches[1]) { throw "$($Matches[2]) does not match SHA256SUMS: the copy is damaged or changed." }
    }
} else { Write-Warning 'No SHA256SUMS next to the files; not checked.' }

$version = ((& $agentSource version) -replace '^itcc-agent\s+', '').Trim()
if ($version -notmatch '^[0-9A-Za-z._-]+$') { throw "Could not read the agent version (got '$version')." }
Step "Installing ITCC agent $version"

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Step "Stopping the running $ServiceName service"
    Stop-Service -Name $ServiceName -Force
    (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}
Get-Process -Name 'itcc-agent' -ErrorAction SilentlyContinue | Stop-Process -Force
# The agent starts one helper per signed-in user; the new agent starts them again (from the new version's folder).
Get-Process -Name 'itcc-helper' -ErrorAction SilentlyContinue | Stop-Process -Force

Step "Creating $ProgramDir and $DataDir"
$versionDir = Join-Path (Join-Path $ProgramDir 'versions') $version
foreach ($d in $ProgramDir, $versionDir, $DataDir) { New-Item -ItemType Directory -Force -Path $d | Out-Null }
foreach ($sub in 'keys', 'state', 'journal', 'tools', 'packages', 'backups', 'logs', 'tmp') { New-Item -ItemType Directory -Force -Path (Join-Path $DataDir $sub) | Out-Null }

Step 'Setting permissions (SYSTEM and Administrators full; Users may only read and run the programs)'
# On each folder only (no /T): what is inside inherits it (the MSI does the same; see installer/wix/Package.wxs).
Run icacls.exe @($ProgramDir, '/inheritance:r', '/grant:r', "${System}:(OI)(CI)F", "${Admins}:(OI)(CI)F", "${Users}:(OI)(CI)RX", '/C', '/Q')
Run icacls.exe @($DataDir, '/inheritance:r', '/grant:r', "${System}:(OI)(CI)F", "${Admins}:(OI)(CI)F", '/C', '/Q')
foreach ($private in 'keys', 'tools', 'tmp') {
    Run icacls.exe @((Join-Path $DataDir $private), '/inheritance:r', '/grant:r', "${System}:(OI)(CI)F", "${Admins}:(OI)(CI)F", '/C', '/Q')
}

Step 'Copying the programs'
Copy-Item -Force $hostSource (Join-Path $ProgramDir 'itcc-host.exe')
Copy-Item -Force $agentSource (Join-Path $versionDir 'itcc-agent.exe')
# The per-user helper sits next to the agent of the same version: the agent starts it in each signed-in user's session.
Copy-Item -Force $helperSource (Join-Path $versionDir 'itcc-helper.exe')
# The version folder holds the whole build (as a self-update lays it down); the service itself runs the host above.
Copy-Item -Force $hostSource (Join-Path $versionDir 'itcc-host.exe')

# The private PowerShell 7 (backlog 2.10), as the build bundled it: dist\<version>\pwsh\ (its files were checked against SHA256SUMS above)
# becomes C:\Program Files\ITCC\pwsh\, replaced whole so no file of an older PowerShell stays behind. The runtime pwsh7 tools
# (sys.winget_ready, app.install / app.update / app.uninstall 2) and the winget_installed verify rule run in it; it inherits the
# Program Files\ITCC permissions set above (Users may read and run, not write).
$pins = $null
$pinFile = Join-Path $SourceDir 'modules\VERSIONS.json'
if (Test-Path $pinFile) { $pins = Get-Content -Raw $pinFile | ConvertFrom-Json }
$pwshSource = Join-Path $SourceDir 'pwsh'
$pwshTarget = Join-Path $ProgramDir 'pwsh'
if (Test-Path (Join-Path $pwshSource 'pwsh.exe')) {
    Step 'Installing ITCC''s PowerShell 7'
    # A tool the old agent was running may still hold the old PowerShell's files open.
    Get-Process -Name 'pwsh' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($pwshTarget + '\', [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force
    if (Test-Path $pwshTarget) { Remove-Item -Recurse -Force $pwshTarget }
    Copy-Item -Recurse -Force $pwshSource $pwshTarget
    $said = (& (Join-Path $pwshTarget 'pwsh.exe') -NoProfile -NonInteractive -Command '$PSVersionTable.PSVersion.ToString()' | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $said -notmatch '^7\.') { throw "ITCC's PowerShell 7 in $pwshTarget does not start (said '$said', exit $LASTEXITCODE)." }
    if ($pins -and $pins.'PowerShell'.version -and $said -ne $pins.'PowerShell'.version) { throw "ITCC's PowerShell 7 says $said, the build pins $($pins.'PowerShell'.version)." }
    Write-Host "    PowerShell $said in $pwshTarget"
} else {
    Write-Warning 'This build has no bundled PowerShell 7 (pwsh\ missing): the winget tools (runtime pwsh7) will fail with runtime_missing.'
}

# Microsoft.WinGet.Client for that PowerShell 7, as the build bundled it: dist\<version>\modules\Microsoft.WinGet.Client\<module version>\
# becomes C:\Program Files\ITCC\modules\Microsoft.WinGet.Client\<module version>\ (ITCC's own module folder; the tools load it from
# there, never from a user's folder). Earlier installs put it in Windows PowerShell's module folder, where it cannot work as SYSTEM
# (it refuses Windows PowerShell 5.1): that copy of the pinned version is removed.
if ($pins) {
    $moduleVersion = $pins.'Microsoft.WinGet.Client'.version
    $moduleSource = Join-Path $SourceDir "modules\Microsoft.WinGet.Client\$moduleVersion"
    $moduleRoot = Join-Path $ProgramDir 'modules\Microsoft.WinGet.Client'
    if (-not (Test-Path (Join-Path $moduleSource 'Microsoft.WinGet.Client.psd1'))) { throw "$moduleSource is incomplete: build again after fetch-winget-module.ps1." }
    Step "Installing the Microsoft.WinGet.Client $moduleVersion module for ITCC's PowerShell 7"
    if (Test-Path $moduleRoot) { Remove-Item -Recurse -Force $moduleRoot }
    New-Item -ItemType Directory -Force -Path (Join-Path $moduleRoot $moduleVersion) | Out-Null
    Copy-Item -Recurse -Force (Join-Path $moduleSource '*') (Join-Path $moduleRoot $moduleVersion)
    $legacy = Join-Path $env:ProgramFiles "WindowsPowerShell\Modules\Microsoft.WinGet.Client\$moduleVersion"
    if (Test-Path $legacy) {
        Write-Host "    removing the copy an earlier ITCC install left in $legacy (Windows PowerShell cannot use it as SYSTEM)"
        Remove-Item -Recurse -Force $legacy
        $parent = Split-Path -Parent $legacy
        if (-not (Get-ChildItem -Force $parent -ErrorAction SilentlyContinue)) { Remove-Item -Force $parent }
    }
} else {
    Write-Warning 'This build has no bundled Microsoft.WinGet.Client module (modules\ missing): winget installs need sys.winget_ready to repair it.'
}
$noBom = New-Object Text.UTF8Encoding $false
[IO.File]::WriteAllText((Join-Path $ProgramDir 'versions\current.json'), ('{"version":"' + $version + '"}'), $noBom)
$pending = Join-Path $ProgramDir 'versions\pending.json'
if (Test-Path $pending) { Remove-Item -Force $pending }

Step 'Enrolling this PC with the server'
$agent = Join-Path $versionDir 'itcc-agent.exe'
# Windows PowerShell 5.1 turns a native program's stderr into errors under 'Stop'; read it as plain text instead.
$ErrorActionPreference = 'Continue'
$keyArgs = @(); if ($Key) { $keyArgs = @('--key', $Key) }     # none = DPAPI, or the key type this PC is already enrolled with
$enrolOutput = & $agent enrol --code $Code --server $Server --env $Env @keyArgs 2>&1 | ForEach-Object { "$_" }
$enrolExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
$enrolOutput | ForEach-Object { Write-Host "    $_" }
if ($enrolExit -ne 0) { throw "Enrolment failed (exit code $enrolExit). The service was not registered; fix the problem and run install.ps1 again." }
$deviceId = ($enrolOutput | Where-Object { $_ -match '^device_id=(\d+)$' } | ForEach-Object { $_ -replace '^device_id=', '' } | Select-Object -First 1)

Step "Registering the $ServiceName service"
$binPath = '"' + (Join-Path $ProgramDir 'itcc-host.exe') + '"'
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Run sc.exe @('config', $ServiceName, 'binPath=', $binPath, 'start=', 'auto')
} else {
    Run sc.exe @('create', $ServiceName, 'binPath=', $binPath, 'start=', 'auto', 'DisplayName=', 'ITCC Host')
}
Run sc.exe @('description', $ServiceName, 'GOLDNET IT Control Centre: runs the ITCC Agent and installs or rolls back its updates.')
Run sc.exe @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/30000/restart/60000')
Run sc.exe @('start', $ServiceName)

Step 'Waiting up to 90 seconds for the first heartbeat'
$beat = Join-Path $DataDir 'state\last_ok_heartbeat'
$deadline = (Get-Date).AddSeconds(90)
$installedAt = Get-Date
while ((Get-Date) -lt $deadline) {
    if ((Test-Path $beat) -and (Get-Item $beat).LastWriteTime -ge $installedAt) { break }
    Start-Sleep -Seconds 3
}
& $agent status
Write-Host ''
if ($deviceId) { Write-Host "Device id: $deviceId" -ForegroundColor Green }
Write-Host 'Next: approve this PC in ITCC (Manage computers). Agent log: C:\ProgramData\ITCC\logs\agent.log'
