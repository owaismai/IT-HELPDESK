# Removes the ITCC agent from this PC: stops and deletes the "ITCC Host" service, ends the agent and every user's helper,
# deletes C:\Program Files\ITCC (with ITCC's PowerShell 7 and its modules) and (unless -KeepData) C:\ProgramData\ITCC including the device key. Run elevated.
# Each user's helper log (%LOCALAPPDATA%\ITCC\helper.log, no secrets) stays in their profile.
# Also retire the PC in ITCC (Manage computers) so the server stops expecting it.
[CmdletBinding()]
param([switch] $KeepData)
$ErrorActionPreference = 'Stop'
$ServiceName = 'ITCC Host'
$ProgramDir = Join-Path $env:ProgramFiles 'ITCC'
$DataDir = Join-Path $env:ProgramData 'ITCC'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this in an elevated (Administrator) PowerShell.' }

if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "==> Stopping and deleting the $ServiceName service"
    & sc.exe stop $ServiceName | Out-Null
    Start-Sleep -Seconds 3
    & sc.exe delete $ServiceName
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed with exit code $LASTEXITCODE" }
}
# The helpers (one per signed-in user, the tray icon) run from Program Files too: end them so the folder can be deleted.
Get-Process -Name 'itcc-agent', 'itcc-host', 'itcc-helper' -ErrorAction SilentlyContinue | Stop-Process -Force
# A tool still running in ITCC's PowerShell 7 (C:\Program Files\ITCC\pwsh) would keep its files open.
Get-Process -Name 'pwsh' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($ProgramDir + '\', [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force

if (Test-Path $ProgramDir) {
    Write-Host "==> Deleting $ProgramDir"
    Remove-Item -Recurse -Force $ProgramDir
}
# The Start menu entry the agent keeps (10 Dec 2026, StartMenuEntry; an MSI removes its own).
foreach ($name in 'ITCC Support.lnk', 'Mikroserv IT Support.lnk', 'Milroserv IT Support.lnk') {
    $link = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) $name
    if (Test-Path $link) {
        Write-Host "==> Deleting $link"
        Remove-Item -Force $link
    }
}
if ($KeepData) {
    Write-Host "==> Keeping $DataDir (-KeepData): the device key and journal stay"
} elseif (Test-Path $DataDir) {
    Write-Host "==> Deleting $DataDir (device key, journal, logs)"
    Remove-Item -Recurse -Force $DataDir
}
Write-Host 'Done. Retire this PC in ITCC (Manage computers) if it is leaving for good.'
