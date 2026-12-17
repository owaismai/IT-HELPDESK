// Real scripts through a real PowerShell: Windows PowerShell 5.1 on Windows (the CI's windows-latest run), pwsh on Linux
// when it is installed; skipped with a reason otherwise. The served script is built as tools-sync builds it: the real
// tools/_lib/header.ps1, a newline, then the tool body. Proves the -File/-ParamsFile contract, the params file
// (non-ASCII text escaped), TEMP, the exit-2 Fail path and the timeout kill (what output survives a kill differs: see that test).
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

/// <summary>
/// Tests that time real processes (powershell.exe, cmd.exe) run on their own, after the parallel tests (CI run 38055546468:
/// this class happened to start in the first seconds of the run, next to three busy test classes, and the very first
/// powershell.exe with the tool environment did not finish a two-line script in 60 s; the same runner's own probe has seen a
/// cold start take 17 s on an idle machine, run 38047690850). One warm-up run first, so no contract test pays the cold start.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealProcessCollection : ICollectionFixture<PowerShellWarmUp>
{
    public const string Name = "real processes";
}

/// <summary>One trivial script through the real runner before the first test (cold start: up to 3 minutes), timed for the reports.</summary>
public sealed class PowerShellWarmUp : IAsyncLifetime
{
    public TimeSpan Took { get; private set; }
    public ProcessOutcome? Outcome { get; private set; }

    public override string ToString() => Outcome is null ? "no warm-up (no PowerShell here)"
        : $"warm-up took {Took.TotalSeconds:0.0} s: exit {Outcome.ExitCode}, timed_out {Outcome.TimedOut}, start_error {Outcome.StartError}";

    public async Task InitializeAsync()
    {
        if (RealPowerShell.Runner() is not { } runner) return;
        using var dir = new TempDir();
        var script = dir.Combine("warm.ps1");
        var paramsFile = dir.Combine("params.json");
        File.WriteAllText(script, PowerShellIntegrationTests.Served("Emit-Result @{ ok = $true }\n"));
        File.WriteAllText(paramsFile, "{}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Outcome = await runner.RunAsync(new ProcessRequest(script, paramsFile, dir.Path, dir.Path, TimeSpan.FromMinutes(3)), CancellationToken.None);
        Took = watch.Elapsed;
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Collection(RealProcessCollection.Name)]
public class PowerShellIntegrationTests(Xunit.Abstractions.ITestOutputHelper output, PowerShellWarmUp warmUp)
{
    /// <summary>The repo's tools/_lib/header.ps1 (root found by RepoTools.Root, whatever the checkout is called).</summary>
    private static string Header() => File.ReadAllText(Path.Combine(RepoTools.Root(), "tools", "_lib", "header.ps1"));

    internal static string Served(string body) => Header() + "\n" + body;

    [PowerShellFact]
    public async Task A_real_script_runs_with_its_params_and_reports_its_result()
    {
        using var t = await ToolRig.CreateAsync(RealPowerShell.Runner());
        t.AddTool("diag.echo", script: Served("""
            $name = Get-Param 'name' 'nobody'
            Write-Output 'some noise first'
            [Console]::Error.WriteLine('a line on stderr')
            Emit-Result @{ ok = $true; name = $name; temp = $env:TEMP; params_file = [bool]$ParamsFile }
            """), paramsSchema: JsonNode.Parse("""{"type":"object","properties":{"name":{"type":"string","maxLength":40}},"additionalProperties":false}""")!.AsObject(),
            verify: JsonNode.Parse("""{"kind":"output_schema"}"""), timeoutS: 60);
        var (result, _) = await t.RunAsync(t.Job(101, "diag.echo", parameters: new JsonObject { ["name"] = "Zoë O'Brien" }, timeoutS: 60));
        Assert.NotNull(result);
        output.WriteLine(warmUp.ToString());
        Assert.True((string)result!["status"]! == "succeeded",
            $"{result.ToJsonString()}\n{warmUp}\nlog: {string.Join(" | ", t.Server.Logs.Select(l => l.Body.ToJsonString()))}");
        Assert.Equal("Zoë O'Brien", (string)result["output"]!["name"]!);
        Assert.Equal(t.Rig.Paths.Tmp, (string)result["output"]!["temp"]!);
        Assert.True((bool)result["verify"]!["ok"]!);
        var log = Assert.Single(t.Server.Logs).Body;
        Assert.Contains("some noise first", (string)log["stdout"]!);
        Assert.Contains("a line on stderr", (string)log["stderr"]!);
    }

    [PowerShellFact]
    public async Task Fail_in_a_real_script_is_exit_2_with_its_code()
    {
        using var t = await ToolRig.CreateAsync(RealPowerShell.Runner());
        t.AddTool("diag.fails", script: Served("Fail 'bad_param' 'older_than_hours must be from 1 to 720'\n"), timeoutS: 60);
        var (result, _) = await t.RunAsync(t.Job(102, "diag.fails", timeoutS: 60));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("exit_2: bad_param: older_than_hours must be from 1 to 720", (string)result["error"]!);
        Assert.Equal(2, (int)result["exit_code"]!);
    }

    /// <summary>
    /// The timeout kill. What we guarantee: TimedOut, no exit code (the job result says "timeout", not exit_n), the tree is
    /// gone well before the script's own 120 s, and whatever stdout the process had written into the pipe is kept. What we do
    /// NOT guarantee: Windows PowerShell 5.1 buffers redirected output inside powershell.exe, so a line written just before a
    /// kill may never reach the pipe (CI run 38035754598: stdout ""). pwsh writes it through, so there it must arrive.
    /// The script also writes a marker file right after its Write-Output, so a miss can be told apart from a kill that came
    /// before the script started. CI run 38045439391 hit exactly that: the kill came at 15 s with no output and no marker
    /// while the other real-script tests passed, i.e. this powershell.exe had not started the script yet (the first, cold
    /// start of Windows PowerShell with the tool environment on a fresh runner, Defender scanning it, can take that long).
    /// So the same runner first runs a trivial script (warm-up, timed and printed), and the kill timeout is 15 s plus twice
    /// the warm-up (at most 60 s).
    /// </summary>
    [PowerShellFact]
    public async Task A_script_that_runs_too_long_is_killed()
    {
        var runner = RealPowerShell.Runner()!;
        using var dir = new TempDir();
        var paramsFile = dir.Combine("params.json");
        File.WriteAllText(paramsFile, "{}");

        var warmScript = dir.Combine("warm.ps1");
        File.WriteAllText(warmScript, Served("Emit-Result @{ ok = $true; ps = [string]$PSVersionTable.PSVersion }\n"));
        var warmWatch = System.Diagnostics.Stopwatch.StartNew();
        var warm = await runner.RunAsync(new ProcessRequest(warmScript, paramsFile, dir.Path, dir.Path, TimeSpan.FromSeconds(120)), CancellationToken.None);
        var warmTook = warmWatch.Elapsed;
        output.WriteLine($"warm-up: exit={warm.ExitCode} timed_out={warm.TimedOut} start_error={warm.StartError} took={warmTook} stdout=[{warm.Stdout.Trim()}] stderr=[{warm.Stderr.Trim()}]");

        var script = dir.Combine("run.ps1");
        var marker = dir.Combine("reached.txt");
        File.WriteAllText(script, Served("Write-Output 'started'\nSet-Content -LiteralPath (Join-Path $PSScriptRoot 'reached.txt') -Value 'yes'\nStart-Sleep -Seconds 120\nEmit-Result @{ ok = $true }\n"));
        // 15 s plus twice what a warm start took here (a slow runner gets longer), at most 60 s.
        var timeout = TimeSpan.FromSeconds(Math.Min(60, 15 + 2 * warmTook.TotalSeconds));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await runner.RunAsync(new ProcessRequest(script, paramsFile, dir.Path, dir.Path, timeout), CancellationToken.None);
        var reached = File.Exists(marker);
        output.WriteLine($"runner={runner.Name} reached_write_output={reached} stdout=[{outcome.Stdout.Trim()}] stderr=[{outcome.Stderr.Trim()}] took={watch.Elapsed}");
        if (!reached)
        {
            // Everything needed to rerun it by hand on the runner.
            output.WriteLine($"command: \"{(runner is WindowsPowerShellRunner ? WindowsPowerShellRunner.PowerShellExe : "pwsh")}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -ParamsFile \"{paramsFile}\" (working dir {dir.Path})");
            if (runner is WindowsPowerShellRunner)
                foreach (var (name, value) in WindowsPowerShellRunner.ToolEnvironment(dir.Path).OrderBy(e => e.Key, StringComparer.Ordinal)) output.WriteLine($"env {name}={value}");
            output.WriteLine("script:\n" + File.ReadAllText(script));
        }
        Assert.True(warm.ExitCode == 0 && warm.Stdout.Contains("ITCC_RESULT", StringComparison.Ordinal), $"the warm-up script did not run: exit {warm.ExitCode}, stderr [{warm.Stderr.Trim()}]");
        Assert.True(outcome.TimedOut);
        Assert.Null(outcome.ExitCode);
        Assert.Null(outcome.StartError);
        Assert.True(watch.Elapsed < timeout + TimeSpan.FromSeconds(45), $"took {watch.Elapsed}: the process tree was not killed at the timeout");
        Assert.True(reached, $"the script never reached its first line within {timeout.TotalSeconds:0} s (the warm-up took {warmTook}), so the kill could not be tested");
        if (runner is PwshRunner) Assert.Contains("started", outcome.Stdout);
        else Assert.True(outcome.Stdout.Length == 0 || outcome.Stdout.Contains("started", StringComparison.Ordinal), $"unexpected stdout: {outcome.Stdout}");
    }
}
