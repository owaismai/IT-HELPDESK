# Code signing for the ITCC agent binaries and the MSI (planning 9.5: an OV certificate). Dot-source it, then call
#   Invoke-ItccSign -Files <paths> [-What 'agent binaries']
# It signs only when both secrets are in the environment (in CI: repository secrets passed as env):
#   ITCC_SIGN_PFX_BASE64    the certificate with its private key, a .pfx file in base64
#   ITCC_SIGN_PFX_PASSWORD  the .pfx password
#   ITCC_SIGN_TIMESTAMP_URL optional RFC 3161 timestamp server (default http://timestamp.digicert.com)
# with signtool from the Windows SDK: SHA-256 file digest, RFC 3161 timestamp (so the signature outlives the certificate), then
# `signtool verify /pa` on every file. Without the secrets it prints ONE notice and signs nothing (returns $false): the build
# goes on unsigned, as before. The .pfx is written to a temporary file only for the signtool run and deleted afterwards; the
# certificate never goes into the repo.
$ErrorActionPreference = 'Stop'

function Find-ItccSigntool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kits) {
        $found = Get-ChildItem -Path $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.Directory.Name -eq 'x64' } | Sort-Object { $_.Directory.Parent.Name } -Descending | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    throw 'signtool.exe was not found (install the Windows SDK signing tools)'
}

function Invoke-ItccSign {
    param([Parameter(Mandatory)] [string[]] $Files, [string] $What = 'files')
    if ([string]::IsNullOrWhiteSpace($env:ITCC_SIGN_PFX_BASE64) -or [string]::IsNullOrWhiteSpace($env:ITCC_SIGN_PFX_PASSWORD)) {
        if (-not $script:ItccSignNoticeShown) {
            $msg = 'Code signing skipped: ITCC_SIGN_PFX_BASE64 / ITCC_SIGN_PFX_PASSWORD are not set, so the agent binaries and the MSI stay unsigned (SmartScreen warns).'
            if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::notice title=ITCC code signing::$msg" } else { Write-Host $msg }
            $script:ItccSignNoticeShown = $true
        }
        return $false
    }
    $signtool = Find-ItccSigntool
    $timestamp = if ($env:ITCC_SIGN_TIMESTAMP_URL) { $env:ITCC_SIGN_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }
    $tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
    $pfx = Join-Path $tempRoot ("itcc-sign-{0}.pfx" -f [guid]::NewGuid().ToString('n'))
    try {
        [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:ITCC_SIGN_PFX_BASE64))
        $paths = @($Files | ForEach-Object { (Resolve-Path $_).Path })
        & $signtool sign /f $pfx /p $env:ITCC_SIGN_PFX_PASSWORD /fd sha256 /tr $timestamp /td sha256 /d 'GOLDNET IT Control Centre' @paths | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "signtool sign exited $LASTEXITCODE for $What" }
        & $signtool verify /pa /q @paths | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "signtool verify exited $LASTEXITCODE for $What" }
        Write-Host "Signed and timestamped $($paths.Count) $What ($timestamp)"
        return $true
    }
    finally {
        if (Test-Path $pfx) { Remove-Item -Force $pfx }
    }
}
