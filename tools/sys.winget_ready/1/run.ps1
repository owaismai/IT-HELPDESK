# sys.winget_ready v1 (R1): makes sure WinGet can be used from the SYSTEM account. The WinGet CLI is not supported as
# SYSTEM; the Microsoft.WinGet.Client PowerShell module is (min PowerShell 5.1), so everything here goes through it.
# Loads the module (the agent installer lays it down), asks Get-WinGetVersion and, when that fails and repair is allowed,
# runs Repair-WinGetPackageManager -AllUsers -Force -Latest and asks again. Installs no app.
try {
    $repairAllowed = [bool](Get-Param 'repair' $true)
    $mod = @(Get-Module -ListAvailable -Name Microsoft.WinGet.Client | Sort-Object Version -Descending) | Select-Object -First 1
    if ($null -eq $mod) {
        Fail 'module_missing' 'The Microsoft.WinGet.Client PowerShell module is not installed on this PC (the ITCC agent installer should have laid it down: re-run the installer).'
    }
    Import-Module -Name Microsoft.WinGet.Client -MinimumVersion $mod.Version
    $moduleVersion = [string]$mod.Version

    $version = $null
    $firstError = $null
    try { $version = [string](Get-WinGetVersion) } catch { $firstError = $_.Exception.Message }

    $repaired = $false
    $repairError = $null
    if ([string]::IsNullOrWhiteSpace($version) -and $repairAllowed) {
        Write-Output "Get-WinGetVersion failed ($firstError); repairing the package manager for all users."
        try {
            Repair-WinGetPackageManager -AllUsers -Force -Latest | Out-Null
            $repaired = $true
        } catch { $repairError = $_.Exception.Message }
        try { $version = [string](Get-WinGetVersion) } catch { $firstError = $_.Exception.Message }
    }

    $ready = -not [string]::IsNullOrWhiteSpace($version)
    $out = @{ ok = $ready; ready = $ready; module_version = $moduleVersion; repaired = $repaired }
    if ($ready) { $out.winget_version = $version.Trim() } else { $out.winget_version = 'not_measured' }
    if (-not $ready) {
        $out.error = 'not_ready'
        $why = 'Get-WinGetVersion failed'
        if ($firstError) { $why = $why + ': ' + (Limit-Text $firstError 500) }
        if ($repairError) { $why = $why + '; repair failed: ' + (Limit-Text $repairError 500) }
        if (-not $repairAllowed) { $why = $why + ' (repair was not allowed)' }
        $out.message = $why
    }
    Emit-Result $out
}
catch { Fail 'unexpected' $_.Exception.Message }
