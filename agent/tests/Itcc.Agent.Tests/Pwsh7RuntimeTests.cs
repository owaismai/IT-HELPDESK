// Backlog 2.10, the PowerShell 7 runtime: the signed manifest entry's runtime picks the PowerShell (winps = Windows PowerShell 5.1,
// pwsh7 = ITCC's own PowerShell 7, SYSTEM only); a missing or broken PowerShell 7 fails the job runtime_missing and never falls back to
// Windows PowerShell; an unknown runtime is refused. Pwsh7Runner's environment and checks, the winget_installed probe through PowerShell
// 7, and the real v2 winget scripts under a real PowerShell 7 (pwsh on the developer machine / the Windows runner) and, on Windows, under
// Windows PowerShell 5.1 (they must stop with runtime_missing there).
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Agent.Tools.Verification;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public class Pwsh7RuntimeTests
{
    private const string Ok = "Emit-Result @{ ok = $true }\r\n";

    [Fact]
    public async Task A_pwsh7_tool_runs_in_PowerShell_7_with_the_same_contract_and_a_winps_tool_in_Windows_PowerShell()
    {
        using var t = await ToolRig.CreateAsync();
        t.Pwsh7.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"ran":"pwsh7"}""")));
        t.AddTool("sys.winget_ready", "2", Ok, runtime: "pwsh7", timeoutS: 900,
            paramsSchema: JsonNode.Parse("""{"type":"object","properties":{"repair":{"type":"boolean"}},"additionalProperties":false}""")!.AsObject());
        t.AddTool("diag.services", "1", Ok);
        t.AddTool("diag.printers", "1", Ok, runtime: "winps");

        var (seven, _) = await t.RunAsync(t.Job(1, "sys.winget_ready", "2", new JsonObject { ["repair"] = true }, timeoutS: 900));
        Assert.Equal("succeeded", (string)seven!["status"]!);
        Assert.Equal("pwsh7", (string)seven["output"]!["ran"]!);
        var call = Assert.Single(t.Pwsh7.Calls);
        Assert.Empty(t.Runner.Calls);
        // The same contract as a Windows PowerShell tool: the stored script, the params file, the agent's tmp folder, the signed timeout.
        Assert.Equal("""{"repair":true}""", call.ParamsJson);
        Assert.Equal(t.Rig.Paths.Tmp, call.Request.TempDirectory);
        Assert.Equal(Path.GetDirectoryName(call.Request.ScriptPath), call.Request.WorkingDirectory);
        Assert.Equal(Ok, call.Script);
        Assert.InRange(call.Request.Timeout.TotalSeconds, 800, 900);

        var (plain, _) = await t.RunAsync(t.Job(2, "diag.services"));
        var (named, _) = await t.RunAsync(t.Job(3, "diag.printers"));
        Assert.Equal("succeeded", (string)plain!["status"]!);
        Assert.Equal("succeeded", (string)named!["status"]!);
        Assert.Equal(2, t.Runner.Calls.Count);          // no runtime = winps = Windows PowerShell 5.1
        Assert.Single(t.Pwsh7.Calls);
    }

    [Fact]
    public async Task A_missing_PowerShell_7_fails_runtime_missing_and_nothing_runs_in_Windows_PowerShell_instead()
    {
        using var t = await ToolRig.CreateAsync();
        t.Pwsh7.Unavailable = @"ITCC's PowerShell 7 is not installed (C:\Program Files\ITCC\pwsh has no pwsh.exe): install or repair the ITCC agent (MSI)";
        t.AddTool("app.install", "2", Ok, runtime: "pwsh7");
        var (result, entry) = await t.RunAsync(t.Job(11, "app.install", "2"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("runtime_missing: ITCC's PowerShell 7 is not installed", (string)result["error"]!);
        Assert.Empty(t.Pwsh7.Calls);
        Assert.Empty(t.Runner.Calls);
        Assert.Null(entry.StartedAt);
        // Refused before the script is even downloaded.
        Assert.Empty(t.Server.RequestsTo("/agent/v1/tools/app.install/2"));
    }

    [Fact]
    public async Task A_PowerShell_7_that_cannot_start_or_whose_NET_host_fails_is_runtime_missing()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("app.update", "2", Ok, runtime: "pwsh7");
        t.Pwsh7.Handler = (_, _) => Task.FromResult(new ProcessOutcome { StartError = @"C:\Program Files\ITCC\pwsh\pwsh.exe could not be started: Access is denied" });
        var (start, _) = await t.RunAsync(t.Job(21, "app.update", "2"));
        Assert.Equal("failed", (string)start!["status"]!);
        Assert.StartsWith("runtime_missing: ", (string)start["error"]!);
        Assert.Contains("could not be started", (string)start["error"]!);

        // 0x80008083: the apphost found no runtime (a damaged pwsh folder); the script never ran.
        t.Pwsh7.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(unchecked((int)0x80008083), "", "You must install .NET to run this application."));
        var (host, _) = await t.RunAsync(t.Job(22, "app.update", "2"));
        Assert.Equal("failed", (string)host!["status"]!);
        Assert.Equal("runtime_missing: ITCC's PowerShell 7 could not start (.NET host exit 0x80008083); the script did not run", (string)host["error"]!);
        Assert.Empty(t.Runner.Calls);

        // An ordinary failing script in PowerShell 7 stays an ordinary failure.
        t.Pwsh7.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(2, FakeProcessRunner.Result("""{"ok":false,"error":"module_missing","message":"not there"}""")));
        var (fail, _) = await t.RunAsync(t.Job(23, "app.update", "2"));
        Assert.Equal("exit_2: module_missing: not there", (string)fail!["error"]!);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("both")]
    public async Task PowerShell_7_runs_as_SYSTEM_only(string runAs)
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("teams.clear_cache", "9", Ok, runAs: runAs, runtime: "pwsh7");
        var (result, _) = await t.RunAsync(t.Job(31, "teams.clear_cache", "9", runAs: runAs));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith($"runtime_unsupported: runtime pwsh7 runs as SYSTEM only, the manifest says run_as {runAs}", (string)result["error"]!);
        Assert.Empty(t.Pwsh7.Calls);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task An_unknown_runtime_is_refused()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.future", "1", Ok, runtime: "pwsh9");
        var (result, _) = await t.RunAsync(t.Job(41, "diag.future"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("unknown_runtime: the manifest says runtime 'pwsh9'; this agent knows winps and pwsh7", (string)result["error"]!);
        Assert.Empty(t.Pwsh7.Calls);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public void The_manifest_entry_carries_the_runtime_and_none_means_Windows_PowerShell()
    {
        var seven = ManifestTool.From(new JsonObject { ["name"] = "app.install", ["version"] = "2", ["kind"] = "powershell", ["runtime"] = "pwsh7" })!;
        Assert.Equal(ToolRuntimes.Pwsh7, seven.Runtime);
        var old = ManifestTool.From(new JsonObject { ["name"] = "diag.services", ["version"] = "1", ["kind"] = "powershell" })!;
        Assert.Equal(ToolRuntimes.WindowsPowerShell, old.Runtime);
        // The server team's real tool.json files: the four winget tools' version 2 run in PowerShell 7 as SYSTEM, version 1 is unchanged.
        foreach (var name in new[] { "sys.winget_ready", "app.install", "app.update", "app.uninstall" })
        {
            var v2 = RepoTools.ToolJson(name, "2");
            Assert.Equal("pwsh7", (string)v2["runtime"]!);
            Assert.Equal("system", (string)v2["run_as"]!);
            Assert.Null(RepoTools.ToolJson(name, "1")["runtime"]);
        }
    }

    [Fact]
    public void Pwsh7Runner_environment_paths_and_host_failure_codes()
    {
        var program = @"C:\Program Files\ITCC";
        var vars = new Dictionary<string, string> { ["SystemRoot"] = @"C:\Windows", ["ProgramFiles"] = @"C:\Program Files", ["COMPUTERNAME"] = "PC-01", ["SECRET_TOKEN"] = "x", ["PSModulePath"] = @"C:\Users\x\Documents\PowerShell\Modules" };
        var env = Pwsh7Runner.ToolEnvironment(program, @"C:\ProgramData\ITCC\tmp", n => vars.TryGetValue(n, out var v) ? v : null);
        Assert.Equal(Path.Combine(program, "modules"), env["PSModulePath"]);                      // ITCC's module folder only
        Assert.StartsWith(Path.Combine(program, "pwsh") + ";", env["PATH"]);
        Assert.Contains(@"C:\Windows\System32", env["PATH"]);
        Assert.Equal("1", env["POWERSHELL_TELEMETRY_OPTOUT"]);
        Assert.Equal("Off", env["POWERSHELL_UPDATECHECK"]);
        Assert.Equal(@"C:\ProgramData\ITCC\tmp", env["TEMP"]);
        Assert.Equal("PC-01", env["COMPUTERNAME"]);
        Assert.False(env.ContainsKey("SECRET_TOKEN"));                                             // nothing else is inherited
        var runner = new Pwsh7Runner(program);
        Assert.Equal(Path.Combine(program, "pwsh", "pwsh.exe"), runner.Executable);
        Assert.Equal(Path.Combine(program, "modules"), runner.ModulePath);
        Assert.True(Pwsh7Runner.IsHostFailure(unchecked((int)0x80008083)));
        Assert.True(Pwsh7Runner.IsHostFailure(unchecked((int)0x80008096)));
        Assert.False(Pwsh7Runner.IsHostFailure(1));
        Assert.False(Pwsh7Runner.IsHostFailure(2));
        Assert.False(Pwsh7Runner.IsHostFailure(-1));
        if (!OperatingSystem.IsWindows()) Assert.Equal("ITCC's PowerShell 7 runs only on Windows", runner.Unavailable);
    }

    [Fact]
    public async Task On_Windows_an_empty_or_incomplete_pwsh_folder_is_unavailable_and_says_why()
    {
        if (!OperatingSystem.IsWindows()) return;           // Unavailable on any other OS (checked above)
        using var dir = new TempDir();
        var runner = new Pwsh7Runner(dir.Path);
        Assert.StartsWith("ITCC's PowerShell 7 is not installed", runner.Unavailable);
        Directory.CreateDirectory(dir.Combine("pwsh"));
        File.WriteAllText(dir.Combine("pwsh", "pwsh.exe"), "not really");
        Assert.Contains("is incomplete (missing pwsh.dll, System.Management.Automation.dll, hostfxr.dll)", runner.Unavailable);
        var outcome = await runner.RunAsync(new ProcessRequest(dir.Combine("x.ps1"), dir.Combine("p.json"), dir.Path, dir.Path, TimeSpan.FromSeconds(30)), CancellationToken.None);
        Assert.Contains("is incomplete", outcome.StartError);
        // The winget_installed probe answers "not evaluable" with the reason, never a guess.
        var probes = new WindowsProbes(dir.Path, runner);
        var p = probes.WingetInstalledVersion("7zip.7zip");
        Assert.False(p.Evaluable);
        Assert.StartsWith("runtime_missing: the winget check runs in ITCC's PowerShell 7", p.Why);
    }

    [Fact]
    public void The_winget_check_answer_is_read_like_a_tool_result()
    {
        static ProcessOutcome Out(string stdout) => new() { ExitCode = 0, Stdout = stdout };
        Assert.Equal("24.08", WingetCheck.Answer(Out("ITCC_RESULT {\"ok\":true,\"installed\":true,\"version\":\"24.08\"}\n"), TimeSpan.FromSeconds(90)).Value);
        var absent = WingetCheck.Answer(Out("ITCC_RESULT {\"ok\":true,\"installed\":false}\n"), TimeSpan.FromSeconds(90));
        Assert.True(absent.Evaluable); Assert.Null(absent.Value);
        var broken = WingetCheck.Answer(Out("ITCC_RESULT {\"ok\":false,\"error\":\"the Microsoft.WinGet.Client module is not in C:\\\\x\"}\n"), TimeSpan.FromSeconds(90));
        Assert.False(broken.Evaluable); Assert.Contains("module is not in", broken.Why);
        var start = WingetCheck.Answer(new ProcessOutcome { StartError = "gone" }, TimeSpan.FromSeconds(90));
        Assert.False(start.Evaluable); Assert.StartsWith("runtime_missing: ", start.Why);
        var slow = WingetCheck.Answer(new ProcessOutcome { TimedOut = true }, TimeSpan.FromSeconds(90));
        Assert.Contains("longer than 90 s", slow.Why);
        // The command loads only ITCC's copy of the module (next to $PSHOME) and refuses anything older than PowerShell 7.
        var command = WingetCheck.Command("7zip.7zip");
        Assert.Contains("Split-Path -Parent $PSHOME", command);
        Assert.Contains("PSVersion.Major -lt 7", command);
        Assert.Contains("Get-WinGetPackage -Id '7zip.7zip' -MatchOption Equals", command);
        Assert.DoesNotContain("Import-Module Microsoft.WinGet.Client", command);
    }
}

/// <summary>A test that needs a real PowerShell 7 (pwsh on PATH or ~/.dotnet/tools; GitHub's Windows runners have one).</summary>
public sealed class Pwsh7FactAttribute : FactAttribute
{
    public Pwsh7FactAttribute()
    {
        if (new PwshRunner().Unavailable is { } why) Skip = $"no PowerShell 7 here ({why}): real-script test skipped";
    }
}

[Collection(RealProcessCollection.Name)]
public class Pwsh7RealScriptTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string Served(string name, string version) =>
        PowerShellIntegrationTests.Served(File.ReadAllText(Path.Combine(RepoTools.Folder(), name, version, "run.ps1")));

    /// <summary>
    /// The real sys.winget_ready 2, as tools-sync serves it (header + run.ps1), through a real PowerShell 7 as the pwsh7 runner: the
    /// header works in PowerShell 7, the version guard lets it through, and with no ITCC module folder next to that pwsh it stops
    /// with module_missing (exit 2), never with a parse error or by loading some other copy of the module.
    /// </summary>
    [Pwsh7Fact]
    public async Task The_real_winget_ready_v2_runs_in_PowerShell_7_and_says_module_missing_without_ITCCs_module()
    {
        var pwsh = new PwshRunner();
        using var t = await ToolRig.CreateAsync(realPwsh7: pwsh);
        t.AddTool("sys.winget_ready", "2", Served("sys.winget_ready", "2"), runtime: "pwsh7", timeoutS: 300,
            paramsSchema: JsonNode.Parse("""{"type":"object","properties":{"repair":{"type":"boolean"}},"additionalProperties":false}""")!.AsObject());
        var (result, _) = await t.RunAsync(t.Job(51, "sys.winget_ready", "2", new JsonObject { ["repair"] = false }, timeoutS: 300));
        output.WriteLine(result!.ToJsonString());
        Assert.Empty(t.Runner.Calls);
        var error = (string?)result["error"] ?? "";
        if (error.StartsWith("exit_2: module_missing: The Microsoft.WinGet.Client module is not in ", StringComparison.Ordinal)) return;
        // A PowerShell 7 that has a "modules" folder next to its own folder (Windows: C:\Program Files\PowerShell\Modules) may hold the
        // module: then it must have been loaded from exactly there, and the script ran to its result line.
        Assert.True(OperatingSystem.IsWindows(), $"unexpected result off Windows: {result.ToJsonString()}");
        var beside = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(pwsh.Executable!)!)!, "modules");
        Assert.StartsWith(beside, (string)result["output"]!["module_path"]!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The winget check of a verify rule parses and runs in a real PowerShell 7; without ITCC's module it says so.</summary>
    [Pwsh7Fact]
    public async Task The_winget_check_command_runs_in_PowerShell_7()
    {
        using var dir = new TempDir();
        var script = dir.Combine("check.ps1");
        File.WriteAllText(script, WingetCheck.Command("7zip.7zip"));
        File.WriteAllText(dir.Combine("p.json"), "{}");
        var outcome = await new PwshRunner().RunAsync(new ProcessRequest(script, dir.Combine("p.json"), dir.Path, dir.Path, TimeSpan.FromMinutes(2)), CancellationToken.None);
        output.WriteLine($"exit {outcome.ExitCode} stdout [{outcome.Stdout.Trim()}] stderr [{outcome.Stderr.Trim()}]");
        var answer = WingetCheck.Answer(outcome, TimeSpan.FromMinutes(2));
        Assert.NotNull(ResultParser.Parse(outcome.Stdout).Output);                     // it parsed and ran to its result line
        // Without a "modules" folder beside that pwsh (always off Windows) it says the module is missing; GitHub's Windows image may
        // have one (C:\Program Files\PowerShell\Modules), and then the check answers.
        Assert.True(answer.Evaluable || answer.Why!.Contains("the Microsoft.WinGet.Client module is not in "), answer.Why);
        if (!OperatingSystem.IsWindows()) Assert.False(answer.Evaluable);
    }

    /// <summary>On Windows: the same served script under Windows PowerShell 5.1 stops at once with runtime_missing (exit 2).</summary>
    [PowerShellFact]
    public async Task Under_Windows_PowerShell_the_v2_winget_scripts_stop_with_runtime_missing()
    {
        if (!OperatingSystem.IsWindows()) return;           // only Windows has Windows PowerShell 5.1
        foreach (var name in new[] { "sys.winget_ready", "app.install", "app.update", "app.uninstall" })
        {
            using var dir = new TempDir();
            var script = dir.Combine("run.ps1");
            File.WriteAllText(script, Served(name, "2"));
            File.WriteAllText(dir.Combine("p.json"), "{}");
            var outcome = await new WindowsPowerShellRunner().RunAsync(new ProcessRequest(script, dir.Combine("p.json"), dir.Path, dir.Path, TimeSpan.FromMinutes(3)), CancellationToken.None);
            output.WriteLine($"{name}: exit {outcome.ExitCode} stdout [{outcome.Stdout.Trim()}]");
            Assert.Equal(2, outcome.ExitCode);
            Assert.Contains("\"error\":\"runtime_missing\"", outcome.Stdout);
        }
    }
}
