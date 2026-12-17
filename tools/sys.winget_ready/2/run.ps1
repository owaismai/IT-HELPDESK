# sys.winget_ready v2 (R1): makes sure WinGet can be used from the SYSTEM account. Version 1 could not: Microsoft.WinGet.Client
# refuses Windows PowerShell 5.1 as SYSTEM ("This cmdlet is not supported in Windows PowerShell"; CI run 38071507886 measured it, and
# measured PowerShell 7.6.6 + the same module working). So this version runs in ITCC's private PowerShell 7 (runtime pwsh7) with the
# module ITCC ships for it (C:\Program Files\ITCC\modules). Loads the module, asks Get-WinGetVersion and, when that fails and repair is
# allowed, runs Repair-WinGetPackageManager -AllUsers -Force -Latest and asks again. Installs no app.
# ---- PowerShell 7 and the WinGet module (the same lines in every runtime pwsh7 winget tool, version 2) ----
# The agent runs this script with C:\Program Files\ITCC\pwsh\pwsh.exe (runtime pwsh7). Under anything older the module would refuse
# to work as SYSTEM, so stop with a clear code instead of a misleading error.
if ($PSVersionTable.PSVersion.Major -lt 7) {
    Fail 'runtime_missing' ("This tool needs ITCC's PowerShell 7 (runtime pwsh7); it was started by PowerShell " + [string]$PSVersionTable.PSVersion + '.')
}
# The module ITCC ships for its PowerShell 7: <ITCC>\modules\Microsoft.WinGet.Client\<version>\ next to <ITCC>\pwsh (= $PSHOME), the
# newest version there; never a copy from a user's or another module folder. $null when it is missing.
function Import-ItccWinGet {
    $root = Join-Path (Join-Path (Split-Path -Parent $PSHOME) 'modules') 'Microsoft.WinGet.Client'
    $dirs = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^[0-9]+(\.[0-9]+){1,3}$' })
    $psd1 = @($dirs | Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'Microsoft.WinGet.Client.psd1' } |
        Where-Object { Test-Path -LiteralPath $_ }) | Select-Object -First 1
    if (-not $psd1) { return $null }
    return (Import-Module -Name $psd1 -Force -PassThru -ErrorAction Stop | Select-Object -First 1)
}
# ---- end of the shared lines ----
try {
    $repairAllowed = [bool](Get-Param 'repair' $true)
    $mod = $null
    try { $mod = Import-ItccWinGet }
    catch { Fail 'module_missing' ('The Microsoft.WinGet.Client module ITCC ships could not be loaded: ' + $_.Exception.Message) }
    if ($null -eq $mod) {
        Fail 'module_missing' ('The Microsoft.WinGet.Client module is not in ' + (Join-Path (Split-Path -Parent $PSHOME) 'modules') + ' (the ITCC agent installer lays it down: run the installer again).')
    }
    $moduleVersion = [string]$mod.Version
    Write-Output ("PowerShell $($PSVersionTable.PSVersion) ($PSHOME), Microsoft.WinGet.Client $moduleVersion from $($mod.ModuleBase)")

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
    $out = @{ ok = $ready; ready = $ready; module_version = $moduleVersion; repaired = $repaired;
        powershell_version = [string]$PSVersionTable.PSVersion; module_path = [string]$mod.ModuleBase }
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
