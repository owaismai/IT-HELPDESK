# app.update v2 (R1): updates one verified winget catalogue item with Update-WinGetPackage (Microsoft.WinGet.Client module),
# silently, to the latest version or to the item's pinned version, in ITCC's private PowerShell 7 (runtime pwsh7): as SYSTEM the
# module refuses Windows PowerShell 5.1, so version 1 could not update anything. "No applicable upgrade" means it is already current
# and counts as done. The item's detection rule (the job's verify) decides afterwards whether the job is Verified. Own packages are
# updated by adding a new catalogue item instead.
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
    $itemId = [string](Get-Param 'item_id' '')
    if ($itemId -notmatch '^[1-9][0-9]{0,11}$') { Fail 'bad_param' 'item_id must be a catalogue item id.' }
    if ([string](Get-Param 'kind' '') -ne 'winget') { Fail 'bad_param' 'Only winget items can be updated in place.' }
    $id = [string](Get-Param 'winget_id' '')
    if ($id -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{1,127}$') { Fail 'bad_param' 'winget_id is not a plain winget package id.' }
    $pin = [string](Get-Param 'version_pin' '')
    if ($pin -and $pin -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$') { Fail 'bad_param' 'version_pin is not a plain version.' }
    $mod = $null
    try { $mod = Import-ItccWinGet }
    catch { Fail 'module_missing' ('The Microsoft.WinGet.Client module ITCC ships could not be loaded (run sys.winget_ready): ' + $_.Exception.Message) }
    if ($null -eq $mod) { Fail 'module_missing' 'The Microsoft.WinGet.Client module is not in the ITCC modules folder (run the ITCC installer again).' }
    Write-Output ("PowerShell $($PSVersionTable.PSVersion), Microsoft.WinGet.Client $($mod.Version)")

    $before = @(Get-WinGetPackage -Id $id -MatchOption Equals -ErrorAction SilentlyContinue) | Select-Object -First 1
    if ($null -eq $before) { Fail 'not_installed' "$id is not installed on this PC: use app.install." }
    $versionBefore = [string]$before.InstalledVersion

    $opts = @{ Id = $id; MatchOption = 'Equals'; Mode = 'Silent'; Source = 'winget' }
    if ($pin) { $opts.Version = $pin }
    $result = Update-WinGetPackage @opts
    $status = [string]$result.Status
    $updated = $false
    if ($status -eq 'Ok') { $updated = $true }
    elseif ($status -ne 'NoApplicableUpgrade') {
        $why = ''
        try { $why = [string]$result.ErrorMessage() } catch { $why = '' }
        Fail 'update_failed' ("winget update of $id ended with status $status (installer exit code $($result.InstallerErrorCode)) " + (Limit-Text $why 500))
    }
    $after = @(Get-WinGetPackage -Id $id -MatchOption Equals -ErrorAction SilentlyContinue) | Select-Object -First 1
    $version = 'not_measured'
    if ($null -ne $after -and $after.InstalledVersion) { $version = [string]$after.InstalledVersion }
    Emit-Result @{ ok = $true; updated = $updated; version_before = $versionBefore; version = $version;
        reboot_required = [bool]$result.RebootRequired; method = 'winget'; winget_status = $status }
}
catch { Fail 'unexpected' $_.Exception.Message }
