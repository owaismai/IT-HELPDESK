# app.install v1 (R1): installs one verified catalogue item machine-wide. The server fills every parameter from the item.
#   kind winget : Install-WinGetPackage from the Microsoft.WinGet.Client module (the WinGet CLI is not supported as SYSTEM;
#                 the module is), exact id, silent, machine scope; an already installed package (at the pinned version) is
#                 left alone.
#   kind package: the agent has downloaded GET /agent/v1/packages/<item_id>, checked it against the signed manifest's sha256
#                 and passed its path as package_path; this script checks the hash again and runs msiexec / the EXE with its
#                 silent arguments / Add-AppxProvisionedPackage for MSIX.
# Exit codes 0, 3010 and 1641 count as installed (3010/1641 = reboot required). Whether the app is really there is decided
# afterwards by the agent with the item's detection rule (the job's verify), not by this script.
try {
    $itemId = [string](Get-Param 'item_id' '')
    if ($itemId -notmatch '^[1-9][0-9]{0,11}$') { Fail 'bad_param' 'item_id must be a catalogue item id.' }
    $kind = [string](Get-Param 'kind' '')
    $detection = [string](Get-Param 'detection' '')
    if ($detection) { Write-Output ('Detection rule (the agent checks it after this script): ' + (Limit-Text $detection 2000)) }
    $rebootCodes = @(3010, 1641)

    if ($kind -eq 'winget') {
        $id = [string](Get-Param 'winget_id' '')
        if ($id -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{1,127}$') { Fail 'bad_param' 'winget_id is not a plain winget package id.' }
        $pin = [string](Get-Param 'version_pin' '')
        if ($pin -and $pin -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$') { Fail 'bad_param' 'version_pin is not a plain version.' }
        try { Import-Module -Name Microsoft.WinGet.Client }
        catch { Fail 'module_missing' ('The Microsoft.WinGet.Client module could not be loaded (run sys.winget_ready): ' + $_.Exception.Message) }

        $before = @(Get-WinGetPackage -Id $id -MatchOption Equals -ErrorAction SilentlyContinue) | Select-Object -First 1
        if ($null -ne $before -and (-not $pin -or [string]$before.InstalledVersion -eq $pin)) {
            Write-Output "$id is already installed (version $($before.InstalledVersion)); nothing to do."
            Emit-Result @{ ok = $true; installed = $true; already_installed = $true; version = [string]$before.InstalledVersion;
                reboot_required = $false; method = 'winget'; exit_code = 0 }
            exit 0
        }

        $opts = @{ Id = $id; MatchOption = 'Equals'; Mode = 'Silent'; Source = 'winget' }
        if ($pin) { $opts.Version = $pin }
        # Machine scope. The module's scope enum (PSPackageInstallScope: Any, User, System, UserOrUnknown, SystemOrUnknown)
        # names it SystemOrUnknown: machine-wide, or the installer's own default when the manifest does not declare a scope
        # (EXE installers; winget's docs call their scope "not necessarily deterministic"). A module that does not know that
        # value refuses the parameter: then -Scope System (machine only) is used.
        $scopeUsed = 'SystemOrUnknown'
        try { $result = Install-WinGetPackage @opts -Scope SystemOrUnknown }
        catch [System.Management.Automation.ParameterBindingException] {
            $scopeUsed = 'System'
            $result = Install-WinGetPackage @opts -Scope System
        }
        $status = [string]$result.Status
        $reboot = [bool]$result.RebootRequired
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
    elseif ($kind -eq 'package') {
        $file = [string](Get-Param 'package_file' '')
        if ($file -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$') { Fail 'bad_param' 'package_file is not a plain file name.' }
        $sha = [string](Get-Param 'sha256' '')
        if ($sha -cnotmatch '^[0-9a-f]{64}$') { Fail 'bad_param' 'sha256 must be 64 lower-case hex characters.' }
        $type = [string](Get-Param 'installer_type' '')
        if (@('msi', 'exe', 'msix') -notcontains $type) { Fail 'bad_param' 'installer_type must be msi, exe or msix.' }
        $silent = [string](Get-Param 'silent_args' '')
        if ($silent -match '[\x00-\x1f]') { Fail 'bad_param' 'silent_args may not contain control characters.' }
        $path = [string](Get-Param 'package_path' '')
        if (-not $path) { Fail 'package_missing' 'No package_path: the agent downloads and checks the package before it runs this script.' }
        # The runner saves the file as <agent data>\packages\<item_id>\<package_file>; any other place is refused.
        $tail = '\packages\' + $itemId + '\' + $file
        if (-not [System.IO.Path]::IsPathRooted($path) -or $path -match '\\\.\.\\' -or -not $path.EndsWith($tail, [System.StringComparison]::OrdinalIgnoreCase)) {
            Fail 'bad_param' "package_path must be a full path ending in $tail."
        }
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail 'package_missing' "The package file $path is not there." }
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($hash -ne $sha) { Fail 'sha256_mismatch' "The package file's sha256 is $hash, the catalogue says $sha." }

        $reboot = $false
        $code = $null
        $method = $type
        $log = $null
        if ($type -eq 'msi') {
            $method = 'msiexec'
            $log = Join-Path $env:TEMP ('itcc-msi-' + $itemId + '.log')
            $argList = '/i "' + $path + '"'
            if ($silent) { $argList = $argList + ' ' + $silent }
            if ($argList -notmatch '(?i)(^|\s)/q') { $argList = $argList + ' /qn' }
            if ($argList -notmatch '(?i)/norestart') { $argList = $argList + ' /norestart' }
            $argList = $argList + ' /L*v "' + $log + '"'
            Write-Output "msiexec.exe $argList"
            $p = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $argList -Wait -PassThru -WindowStyle Hidden
            $code = [int]$p.ExitCode
        }
        elseif ($type -eq 'exe') {
            if (-not $silent) { Fail 'no_silent_args' 'An EXE installer needs its silent arguments (otherwise it waits for someone to click).' }
            Write-Output "$file $silent"
            $p = Start-Process -FilePath $path -ArgumentList $silent -Wait -PassThru -WindowStyle Hidden
            $code = [int]$p.ExitCode
        }
        else {
            $method = 'appx_provisioned'
            $r = Add-AppxProvisionedPackage -Online -PackagePath $path -SkipLicense
            $code = 0
            if ($null -ne $r -and $r.RestartNeeded) { $reboot = $true }
        }
        if ($rebootCodes -contains $code) { $reboot = $true }
        elseif ($code -ne 0) {
            if ($log -and (Test-Path -LiteralPath $log)) {
                Write-Output '--- last lines of the msiexec log ---'
                Get-Content -LiteralPath $log -Tail 40 -ErrorAction SilentlyContinue | ForEach-Object { Write-Output (Limit-Text $_ 400) }
            }
            Fail 'install_failed' "The installer ($method) ended with exit code $code."
        }
        Emit-Result @{ ok = $true; installed = $true; version = 'not_measured'; reboot_required = $reboot; method = $method; exit_code = $code }
    }
    else { Fail 'bad_param' 'kind must be winget or package.' }
}
catch { Fail 'unexpected' $_.Exception.Message }
