# app.update v1 (R1): updates one verified winget catalogue item with Update-WinGetPackage (Microsoft.WinGet.Client
# module; the WinGet CLI is not supported as SYSTEM), silently, to the latest version or to the item's pinned version.
# "No applicable upgrade" means it is already current and counts as done. The item's detection rule (the job's verify)
# decides afterwards whether the job is Verified. Own packages are updated by adding a new catalogue item instead.
try {
    $itemId = [string](Get-Param 'item_id' '')
    if ($itemId -notmatch '^[1-9][0-9]{0,11}$') { Fail 'bad_param' 'item_id must be a catalogue item id.' }
    if ([string](Get-Param 'kind' '') -ne 'winget') { Fail 'bad_param' 'Only winget items can be updated in place.' }
    $id = [string](Get-Param 'winget_id' '')
    if ($id -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{1,127}$') { Fail 'bad_param' 'winget_id is not a plain winget package id.' }
    $pin = [string](Get-Param 'version_pin' '')
    if ($pin -and $pin -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$') { Fail 'bad_param' 'version_pin is not a plain version.' }
    try { Import-Module -Name Microsoft.WinGet.Client }
    catch { Fail 'module_missing' ('The Microsoft.WinGet.Client module could not be loaded (run sys.winget_ready): ' + $_.Exception.Message) }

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
