// The winget_installed check of a verify rule (backlog 2.10): the PowerShell 7 command WindowsProbes runs through ITCC's own pwsh
// (the Microsoft.WinGet.Client module from <ITCC>\modules, never another copy; Get-WinGetPackage -Id <id> -MatchOption Equals) and
// how its answer becomes a probe result. Kept apart from WindowsProbes so the tests read and run the same command on any OS.
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools.Verification;

public static class WingetCheck
{
    /// <summary>The PowerShell 7 command of the winget check (it must parse and import only ITCC's module).</summary>
    public static string Command(string id)
    {
        // id has already passed Verifier's ^[A-Za-z0-9][A-Za-z0-9._+-]*$ check, so it cannot break out of the quotes.
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            try {
                if ($PSVersionTable.PSVersion.Major -lt 7) { throw "the winget check needs PowerShell 7, this is $($PSVersionTable.PSVersion)" }
                $root = Join-Path (Join-Path (Split-Path -Parent $PSHOME) 'modules') 'Microsoft.WinGet.Client'
                $psd1 = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^[0-9]+(\.[0-9]+){1,3}$' } |
                    Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'Microsoft.WinGet.Client.psd1' } |
                    Where-Object { Test-Path -LiteralPath $_ }) | Select-Object -First 1
                if (-not $psd1) { throw "the Microsoft.WinGet.Client module is not in $root" }
                Import-Module -Name $psd1 -Force
                $p = @(Get-WinGetPackage -Id '{{id}}' -MatchOption Equals) | Select-Object -First 1
                if ($null -eq $p) { Write-Output 'ITCC_RESULT {"ok":true,"installed":false}' }
                else { Write-Output ('ITCC_RESULT ' + (@{ ok = $true; installed = $true; version = [string]$p.InstalledVersion } | ConvertTo-Json -Compress)) }
            } catch { Write-Output ('ITCC_RESULT ' + (@{ ok = $false; error = [string]$_.Exception.Message } | ConvertTo-Json -Compress)) }
            """;
    }

    /// <summary>What the winget check's process said, as a probe answer .</summary>
    public static Probe<string?> Answer(ProcessOutcome outcome, TimeSpan timeout)
    {
        if (outcome.StartError is { } start) return Probe<string?>.NotEvaluable($"runtime_missing: the winget check could not start ITCC's PowerShell 7: {start}");
        if (outcome.TimedOut) return Probe<string?>.NotEvaluable($"winget check took longer than {timeout.TotalSeconds:0} s");
        var parsed = ResultParser.Parse(outcome.Stdout);
        if (parsed.Output is not { } o) return Probe<string?>.NotEvaluable($"winget check gave no result ({parsed.Error})");
        if (o["ok"] is not JsonValue ok || ok.GetValueKind() != JsonValueKind.True)
            return Probe<string?>.NotEvaluable($"winget check failed: {(o["error"] is JsonValue err ? err.ToString() : "unknown error")}");
        if (o["installed"] is not JsonValue installed || installed.GetValueKind() != JsonValueKind.True) return Probe<string?>.Of(null);
        return Probe<string?>.Of(o["version"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "");
    }
}
