# app.install v2 (R1): installs one verified winget catalogue item machine-wide with Install-WinGetPackage from the
# Microsoft.WinGet.Client module, in ITCC's private PowerShell 7 (runtime pwsh7): as SYSTEM the module refuses Windows PowerShell 5.1,
# which is why version 1 could not install a winget item on any PC. Exact id, silent, machine scope; an already installed package
# (at the pinned version) is left alone. Own packages (MSI, EXE, MSIX) are not for this version: the server sends them to version 1
# (Windows PowerShell 5.1), which takes their kind. Whether the app is really there is decided afterwards by the agent with the item's
# detection rule (the job's verify), not by this script.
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
    if ([string](Get-Param 'kind' '') -ne 'winget') { Fail 'bad_param' 'Version 2 installs winget items only (own packages use app.install version 1).' }
    $detection = [string](Get-Param 'detection' '')
    if ($detection) { Write-Output ('Detection rule (the agent checks it after this script): ' + (Limit-Text $detection 2000)) }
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
    if ($null -ne $before -and (-not $pin -or [string]$before.InstalledVersion -eq $pin)) {
        Write-Output "$id is already installed (version $($before.InstalledVersion)); nothing to do."
        Emit-Result @{ ok = $true; installed = $true; already_installed = $true; version = [string]$before.InstalledVersion;
            reboot_required = $false; method = 'winget'; exit_code = 0 }
        exit 0
    }

    $opts = @{ Id = $id; MatchOption = 'Equals'; Mode = 'Silent'; Source = 'winget' }
    if ($pin) { $opts.Version = $pin }
    # Machine scope. The module's scope enum (PSPackageInstallScope: Any, User, System, UserOrUnknown, SystemOrUnknown) names it
    # SystemOrUnknown: machine-wide, or the installer's own default when the manifest does not declare a scope (EXE installers). A
    # module that does not know that value refuses the parameter: then -Scope System (machine only) is used.
    $scopeUsed = 'SystemOrUnknown'
    Write-Output "Install-WinGetPackage -Id $id -MatchOption Equals -Mode Silent -Source winget -Scope $scopeUsed$(if ($pin) { " -Version $pin" })"
    try { $result = Install-WinGetPackage @opts -Scope SystemOrUnknown }
    catch [System.Management.Automation.ParameterBindingException] {
        $scopeUsed = 'System'
        $result = Install-WinGetPackage @opts -Scope System
    }
    $status = [string]$result.Status
    $reboot = [bool]$result.RebootRequired
    Write-Output "winget status $status, installer exit code $($result.InstallerErrorCode), reboot required $reboot"
    if ($status -ne 'Ok') {
        $why = ''
        try { $why = [string]$result.ErrorMessage() } catch { $why = '' }
        Fail 'install_failed' ("winget install of $id ended with status $status (installer exit code $($result.InstallerErrorCode), extended $($result.ExtendedErrorCode)) " + (Limit-Text $why 500))
    }
    $after = @(Get-WinGetPackage -Id $id -MatchOption Equals -ErrorAction SilentlyContinue) | Select-Object -First 1
    $version = 'not_measured'
    if ($null -ne $after -and $after.InstalledVersion) { $version = [string]$after.InstalledVersion }
    Emit-Result @{ ok = $true; installed = $true; already_installed = $false; version = $version; reboot_required = $reboot;
        method = 'winget'; scope = $scopeUsed; winget_status = $status; exit_code = 0 }
}
catch { Fail 'unexpected' $_.Exception.Message }
