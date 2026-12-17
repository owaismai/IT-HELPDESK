# app.install_m365 v2 (R2, run_as system): installs or changes Microsoft 365 Apps with the Office Deployment Tool (ODT) and a catalogue
# item of kind m365config (a configuration.xml the server checked). The agent has downloaded the XML to package_path and checked its
# sha256 (runner contract, itcc/tools/README.md); this script checks path and hash again, reads the products, gets ODT's setup.exe
# (fresh from Microsoft, signed by Microsoft; a signed copy already in %ProgramData%\ITCC\downloads\ODT is used when the download
# fails), runs setup.exe /configure <xml> (ODT closes Office itself: the XML must say FORCEAPPSHUTDOWN TRUE), prints progress every
# minute, and checks afterwards that every requested product is in ClickToRun\Configuration ProductReleaseIds.
# v2 (Phase 2): setup.exe from the ITCC mirror when the job names one (mirror_path: the agent's second package, hash-checked), never the CDN then.
try {
    # Office Deployment Tool setup.exe. Microsoft's documented link (learn.microsoft.com/microsoft-365-apps/deploy/overview-office-
    # deployment-tool: https://go.microsoft.com/fwlink/p/?LinkID=626065) opens the Download Center page (id 49117), not the file,
    # so a script cannot use it. This Office CDN address served the current ODT setup.exe on 10 Oct 2026 (7,194,464 bytes,
    # "Microsoft 365 and Office" 16.0.20326.20112 = ODT release of 9 Sep 2026) but is not named on a Learn page: UNVERIFIED as a
    # documented link (planning/15_RESEARCH_NOTES.md section 6). What runs is only ever a setup.exe validly signed by Microsoft.
    $OdtUrl = 'https://officecdn.microsoft.com/pr/wsus/setup.exe'
    $itemId = [string](Get-Param 'item_id' '')
    $file = [string](Get-Param 'package_file' '')
    $want = [string](Get-Param 'sha256' '')
    $path = [string](Get-Param 'package_path' '')
    if ($itemId -notmatch '^[1-9][0-9]{0,11}$') { Fail 'bad_param' 'item_id' }
    if ($file -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,115}\.[Xx][Mm][Ll]$') { Fail 'bad_param' 'package_file: an .xml file name' }
    if ($want -notmatch '^[0-9a-f]{64}$') { Fail 'bad_param' 'sha256' }
    if (-not [Security.Principal.WindowsIdentity]::GetCurrent().IsSystem) { Fail 'needs_system' 'Installing Office runs as SYSTEM.' }
    $expected = Join-Path $env:ProgramData ("ITCC\packages\$itemId\$file")
    if (-not $path) { Fail 'no_package' 'package_path is missing: the agent did not download the configuration.' }
    if ([IO.Path]::GetFullPath($path) -ne [IO.Path]::GetFullPath($expected)) { Fail 'bad_package_path' "package_path must be $expected" }
    if (-not (Test-Path -LiteralPath $path)) { Fail 'no_package' "$path does not exist" }
    $got = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($got -ne $want) { Fail 'package_sha256_mismatch' "The configuration's sha256 is $got, not $want." }

    # The configuration (the server checked it on upload; read again for the products and the shutdown rule).
    $doc = New-Object System.Xml.XmlDocument
    $doc.XmlResolver = $null
    $doc.Load($path)
    if ($doc.DocumentElement.Name -ne 'Configuration') { Fail 'bad_config' 'The XML root is not <Configuration>.' }
    $requested = @($doc.SelectNodes('/Configuration/Add/Product') | ForEach-Object { [string]$_.GetAttribute('ID') } | Where-Object { $_ })
    $removing = @($doc.SelectNodes('/Configuration/Remove/Product') | ForEach-Object { [string]$_.GetAttribute('ID') } | Where-Object { $_ })
    if (($requested.Count + $removing.Count) -eq 0) { Fail 'bad_config' 'The configuration names no <Product ID="...">.' }
    $force = $doc.SelectSingleNode("/Configuration/Property[@Name='FORCEAPPSHUTDOWN']")
    if ($null -eq $force -or [string]$force.GetAttribute('Value') -ne 'TRUE') { Fail 'bad_config' 'The configuration must set <Property Name="FORCEAPPSHUTDOWN" Value="TRUE" /> (ITCC tells the user Office will be closed).' }
    $display = $doc.SelectSingleNode('/Configuration/Display')
    if ($null -eq $display -or [string]$display.GetAttribute('Level') -ne 'None') { Fail 'bad_config' 'The configuration must set <Display Level="None" AcceptEULA="TRUE" /> (it runs unattended).' }

    # Phase 2, the ITCC mirror of setup.exe (the runner's second package: mirror_item_id, mirror_file, mirror_sha256 -> mirror_path).
    $mItem = [string](Get-Param 'mirror_item_id' '')
    $mFile = [string](Get-Param 'mirror_file' '')
    $mSha = [string](Get-Param 'mirror_sha256' '')
    $mPath = [string](Get-Param 'mirror_path' '')
    $useMirror = $false
    if ($mItem -or $mFile -or $mSha) {
        if ($mItem -notmatch '^[1-9][0-9]{0,11}$' -or $mFile -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$' -or $mSha -notmatch '^[0-9a-f]{64}$') { Fail 'bad_param' 'mirror_item_id, mirror_file and mirror_sha256' }
        if (-not $mPath) { Fail 'mirror_not_downloaded' 'The job names the ITCC mirror of setup.exe but the agent did not download it (mirror_path is missing: an agent older than the mirror contract).' }
        $mExpected = Join-Path $env:ProgramData ("ITCC\packages\$mItem\$mFile")
        if ([IO.Path]::GetFullPath($mPath) -ne [IO.Path]::GetFullPath($mExpected)) { Fail 'bad_package_path' "mirror_path must be $mExpected" }
        if (-not (Test-Path -LiteralPath $mPath)) { Fail 'mirror_not_downloaded' "$mPath does not exist" }
        $mGot = (Get-FileHash -LiteralPath $mPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($mGot -ne $mSha) { Fail 'mirror_sha256_mismatch' "The mirrored setup.exe's sha256 is $mGot, not $mSha." }
        $useMirror = $true
    } elseif ($mPath) { Fail 'bad_param' 'mirror_path without the mirrored file it belongs to' }

    # ODT setup.exe: from the mirror, or download fresh and fall back to a signed copy already there.
    $root = Join-Path $env:ProgramData 'ITCC\downloads'
    $odtDir = Join-Path $root 'ODT'
    New-Item -ItemType Directory -Force -Path $odtDir | Out-Null
    $o = & (Join-Path $env:SystemRoot 'System32\icacls.exe') $root '/inheritance:r' '/grant:r' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' '/T' '/C' '/Q' 2>&1
    if ($LASTEXITCODE -ne 0) { Fail 'acl_failed' "icacls on $root exited $($LASTEXITCODE): $(Limit-Text ($o | Out-String) 300)" }
    function Test-MicrosoftSigned([string]$Path) {
        $s = Get-AuthenticodeSignature -LiteralPath $Path
        return ([string]$s.Status -eq 'Valid' -and [string]$s.SignerCertificate.Subject -match 'O=Microsoft Corporation')
    }
    $setup = Join-Path $odtDir 'setup.exe'
    $part = "$setup.part"
    $source = $null
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try {
        Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($useMirror) { Copy-Item -LiteralPath $mPath -Destination $part -Force }
        else { Invoke-WebRequest -Uri $OdtUrl -OutFile $part -UseBasicParsing -TimeoutSec 600 }
        $len = [long](Get-Item -LiteralPath $part).Length
        $info = (Get-Item -LiteralPath $part).VersionInfo
        if ($len -lt 1MB -or $len -gt 50MB) { throw "the download is $len bytes, not the 1-50 MB ODT's setup.exe is" }
        if (-not (Test-MicrosoftSigned $part)) { throw 'the download is not validly signed by Microsoft' }
        if ([string]$info.ProductName -notmatch 'Office') { throw "the download says it is '$($info.ProductName)', not Microsoft Office's setup" }
        Move-Item -LiteralPath $part -Destination $setup -Force
        $source = 'downloaded'
        if ($useMirror) { $source = "ITCC mirror (catalogue item $mItem)" }
    } catch {
        Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($useMirror) { Fail 'mirror_bad' "The ITCC mirror's setup.exe is not usable: $($_.Exception.Message)" }
        Write-Output "ODT download not used: $($_.Exception.Message)"
        if ((Test-Path -LiteralPath $setup) -and (Test-MicrosoftSigned $setup)) { $source = 'cached' }
        else { Fail 'odt_missing' "No usable ODT setup.exe: the download failed ($($_.Exception.Message)) and $setup is not there (a technician may place Microsoft's setup.exe there)." }
    }
    $odtVersion = [string](Get-Item -LiteralPath $setup).VersionInfo.FileVersion

    $cfg = 'HKLM:\SOFTWARE\Microsoft\Office\ClickToRun\Configuration'
    function Get-C2rValue([string]$Name) {
        if (-not (Test-Path -LiteralPath $cfg)) { return $null }
        $p = (Get-ItemProperty -LiteralPath $cfg -ErrorAction SilentlyContinue).PSObject.Properties[$Name]
        if ($p) { return [string]$p.Value }
        return $null
    }
    $versionBefore = Get-C2rValue 'VersionToReport'
    $productsBefore = Get-C2rValue 'ProductReleaseIds'
    Write-Output "ODT $odtVersion ($source): setup.exe /configure $file; products $($requested -join ', ')"
    $started = Get-Date
    $p = Start-Process -FilePath $setup -ArgumentList @('/configure', "`"$path`"") -WorkingDirectory $odtDir -PassThru -WindowStyle Hidden
    # Progress for the job log: one line a minute (elapsed time, what Click-to-Run reports so far). 52 minutes at most.
    $limit = $started.AddMinutes(52)
    while (-not $p.WaitForExit(60000)) {
        if ((Get-Date) -gt $limit) { try { $p.Kill() } catch { }; Fail 'timeout' 'ODT did not finish within 52 minutes (the install may go on in the background; check diag.office_config later).' }
        Write-Output ("{0:N0} min: still installing (Click-to-Run version now '{1}')" -f ((Get-Date) - $started).TotalMinutes, (Get-C2rValue 'VersionToReport'))
    }
    $exit = [int]$p.ExitCode
    $waited = [int]((Get-Date) - $started).TotalSeconds
    $after = Get-C2rValue 'ProductReleaseIds'
    $have = @(([string]$after) -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $missing = @($requested | Where-Object { $have -notcontains $_ })
    $stillThere = @($removing | Where-Object { $have -contains $_ })
    # ODT's own log (in this process's TEMP), newest one written since the start: the last 30 lines.
    $logTail = $null
    $log = Get-ChildItem -LiteralPath $env:TEMP -Filter '*.log' -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $started } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) { $logTail = Limit-Text ((Get-Content -LiteralPath $log.FullName -Tail 30 -ErrorAction SilentlyContinue) -join "`n") 4000 }
    $out = @{ ok = ($exit -eq 0 -and $missing.Count -eq 0 -and $stillThere.Count -eq 0); exit_code = $exit; odt_version = $odtVersion; odt_source = $source;
        products_requested = $requested; products_removed = $removing; products_before = $productsBefore; products_after = $have; products_missing = $missing;
        products_not_removed = $stillThere; version_before = $versionBefore; version_after = (Get-C2rValue 'VersionToReport');
        channel_url_after = (Get-C2rValue 'UpdateChannel'); waited_s = $waited; log_tail = $logTail }
    if ($exit -ne 0) { Write-Output ('ITCC_PARTIAL ' + ($out | ConvertTo-Json -Compress -Depth 5)); Fail 'odt_failed' "setup.exe /configure exited $exit (see log_tail in the job log)." }
    if ($missing.Count -gt 0 -or $stillThere.Count -gt 0) { Write-Output ('ITCC_PARTIAL ' + ($out | ConvertTo-Json -Compress -Depth 5)); Fail 'products_missing' "After ODT: missing $($missing -join ', '); still installed $($stillThere -join ', ')." }
    Emit-Result $out
}
catch { Fail 'unexpected' $_.Exception.Message }
