# ITCC tool header (itcc/tools/_lib/header.ps1). tools-sync puts it in front of every tool's run.ps1, so each served
# script reads its parameters and reports its result the same way. Windows PowerShell 5.1 compatible, plain ASCII only.
# Contract (itcc/tools/README.md): the agent runs  powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File run.ps1 -ParamsFile params.json
# and takes the LAST line starting with "ITCC_RESULT " from stdout as the result (JSON). Exit 0 = ran, 2 = Fail was called.
[CmdletBinding()]
param([string]$ParamsFile)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$P = if ($ParamsFile) { Get-Content -Raw -LiteralPath $ParamsFile | ConvertFrom-Json } else { @{} }

# One result line on stdout: ITCC_RESULT {json}. Call it once, at the end.
function Emit-Result($obj) {
    Write-Output ('ITCC_RESULT ' + ($obj | ConvertTo-Json -Compress -Depth 8))
}

# A failure the tool understands (code = short snake_case word). Ends the script with exit code 2.
function Fail($code, $msg) {
    Emit-Result @{ ok = $false; error = $code; message = [string]$msg }
    exit 2
}

# A parameter by name, or $Default when it was not given. Works for the parsed JSON object and for the empty @{}.
# A list comes back unrolled by PowerShell: wrap the call in @(...) to always get an array.
function Get-Param([string]$Name, $Default = $null) {
    if ($P -is [System.Collections.IDictionary]) {
        if ($P.Contains($Name) -and $null -ne $P[$Name]) { return $P[$Name] }
        return $Default
    }
    $prop = $P.PSObject.Properties[$Name]
    if ($null -ne $prop -and $null -ne $prop.Value) { return $prop.Value }
    return $Default
}

# Runs a script block and returns its value, or the text 'not_measured' when it throws (a missing module, no permission).
# The server and the pages show 'not_measured' as "Not measured"; a value is never invented. -AsList always returns an
# array (PowerShell would otherwise turn a list of one into a single item, and an empty list into nothing).
function Invoke-Measured([scriptblock]$Block, [switch]$AsList) {
    try {
        if ($AsList) { return ,@(& $Block) }
        return (& $Block)
    } catch { return 'not_measured' }
}

# A date as UTC ISO text ('2026-10-10T08:00:00Z'), or $null.
function ConvertTo-IsoUtc($Date) {
    if ($null -eq $Date) { return $null }
    try { return ([datetime]$Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') } catch { return $null }
}

# Text cut to at most $Max characters (event messages, document names), so one huge value cannot swell the result.
function Limit-Text($Text, [int]$Max = 2048) {
    if ($null -eq $Text) { return $null }
    $s = [string]$Text
    if ($s.Length -gt $Max) { return $s.Substring(0, $Max) }
    return $s
}

# ---- tool body (run.ps1) follows ----
