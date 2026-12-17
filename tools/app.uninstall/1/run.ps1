# app.uninstall v1 (R2, disruptive): removes one catalogue item from the PC. The server fills every parameter from the item;
# the job cannot be queued until the approvals module (task 1.4) exists, and this version stays a draft until the owner
# activates it after a passed test. Methods (the item's uninstall rule, JSON text):
#   {kind:'winget'}                          Uninstall-WinGetPackage (Microsoft.WinGet.Client), exact id, silent
#   {kind:'msi_product_code', code:'{GUID}'} msiexec /x {GUID} /qn /norestart
#   {kind:'command', command, args}          a full path to an uninstaller .exe that exists, with its silent arguments
# Exit codes 0, 3010 and 1641 count as removed (3010/1641 = reboot required).
try {
    $itemId = [string](Get-Param 'item_id' '')
    if ($itemId -notmatch '^[1-9][0-9]{0,11}$') { Fail 'bad_param' 'item_id must be a catalogue item id.' }
    $raw = [string](Get-Param 'uninstall' '')
    if (-not $raw) { Fail 'bad_param' 'The item has no uninstall rule.' }
    try { $rule = $raw | ConvertFrom-Json } catch { Fail 'bad_param' 'The uninstall rule is not valid JSON.' }
    $how = [string]$rule.kind
    $reboot = $false
    $code = 0

    if ($how -eq 'winget') {
        $id = [string](Get-Param 'winget_id' '')
        if ($id -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{1,127}$') { Fail 'bad_param' 'winget_id is not a plain winget package id.' }
        try { Import-Module -Name Microsoft.WinGet.Client }
        catch { Fail 'module_missing' ('The Microsoft.WinGet.Client module could not be loaded: ' + $_.Exception.Message) }
        $present = @(Get-WinGetPackage -Id $id -MatchOption Equals -ErrorAction SilentlyContinue) | Select-Object -First 1
        if ($null -eq $present) {
            Emit-Result @{ ok = $true; uninstalled = $true; already_absent = $true; method = 'winget'; reboot_required = $false; exit_code = 0 }
            exit 0
        }
        $result = Uninstall-WinGetPackage -Id $id -MatchOption Equals -Mode Silent
        $status = [string]$result.Status
        if ($status -ne 'Ok') {
            $why = ''
            try { $why = [string]$result.ErrorMessage() } catch { $why = '' }
            Fail 'uninstall_failed' ("winget uninstall of $id ended with status $status " + (Limit-Text $why 500))
        }
        $reboot = [bool]$result.RebootRequired
    }
    elseif ($how -eq 'msi_product_code') {
        $productCode = [string]$rule.code
        if ($productCode -notmatch '^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$') { Fail 'bad_param' 'The MSI product code is not a {GUID}.' }
        $argList = '/x ' + $productCode + ' /qn /norestart'
        Write-Output "msiexec.exe $argList"
        $p = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $argList -Wait -PassThru -WindowStyle Hidden
        $code = [int]$p.ExitCode
        if ($code -eq 1605) { $code = 0; Write-Output 'msiexec 1605: the product is not installed (already absent).' }
    }
    elseif ($how -eq 'command') {
        $cmd = [Environment]::ExpandEnvironmentVariables([string]$rule.command)
        $cmdArgs = [string]$rule.args
        if (-not [System.IO.Path]::IsPathRooted($cmd) -or $cmd -notmatch '(?i)\.exe$' -or $cmd -match '\\\.\.\\') { Fail 'bad_param' 'The uninstall command must be a full path to an .exe.' }
        if ($cmdArgs -match '[\x00-\x1f]') { Fail 'bad_param' 'The uninstall arguments may not contain control characters.' }
        if (-not (Test-Path -LiteralPath $cmd -PathType Leaf)) { Fail 'uninstaller_missing' "$cmd is not there (the app may already be gone)." }
        Write-Output "$cmd $cmdArgs"
        if ($cmdArgs) { $p = Start-Process -FilePath $cmd -ArgumentList $cmdArgs -Wait -PassThru -WindowStyle Hidden }
        else { $p = Start-Process -FilePath $cmd -Wait -PassThru -WindowStyle Hidden }
        $code = [int]$p.ExitCode
    }
    else { Fail 'bad_param' "Unknown uninstall kind '$how'." }

    if (@(3010, 1641) -contains $code) { $reboot = $true }
    elseif ($code -ne 0) { Fail 'uninstall_failed' "The uninstaller ($how) ended with exit code $code." }
    Emit-Result @{ ok = $true; uninstalled = $true; method = $how; reboot_required = $reboot; exit_code = $code }
}
catch { Fail 'unexpected' $_.Exception.Message }
