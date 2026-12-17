// The tool runner end to end against the fake server: a job is leased, its tool checked against the signed manifest,
// the script downloaded and sha256-checked, run (FakeProcessRunner), parsed, checked and verified, then log and result
// posted. Also every way a job ends without running, 409 handling, log truncation and a crash mid-run; the run cut to what
// is left of the server's lease (timeout_s + 60 s, which progress does not extend) and the keep-alive progress of long runs.
using System.Text;
using System.Text.Json.Nodes;
using Itcc.Agent.Runtime;
using Itcc.Agent.Tools;
using Itcc.Shared.Journal;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public class ToolRunnerTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static readonly JsonObject SpoolerParams = Obj("""{"type":"object","properties":{"clear_queue":{"type":"boolean","default":false}},"required":[],"additionalProperties":false}""");
    private static readonly JsonObject SpoolerVerify = Obj("""{"kind":"service_state","service":"Spooler","state":"Running"}""");

    [Fact]
    public async Task Success_is_run_checked_verified_logged_and_reported()
    {
        using var t = await ToolRig.CreateAsync();
        var sha = t.AddTool("printer.spooler_reset", paramsSchema: SpoolerParams, verify: SpoolerVerify, timeoutS: 120);
        t.Probes.Services["Spooler"] = "Running";
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"spooler_state":"Running","jobs_cleared":3}"""), "a warning\n"));

        var (result, entry) = await t.RunAsync(t.Job(11, "printer.spooler_reset", parameters: Obj("""{"clear_queue":true}""")));

        Assert.NotNull(result);
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(0, (int)result["exit_code"]!);
        Assert.Equal(3, (int)result["output"]!["jobs_cleared"]!);
        Assert.True((bool)result["verify"]!["ok"]!);
        Assert.Equal("service Spooler is Running", (string)result["verify"]!["detail"]!);
        Assert.NotNull(result["started_at"]);
        Assert.NotNull(result["finished_at"]);
        Assert.Null(result["error"]);
        Assert.Equal(JournalStates.Finished, entry.State);
        Assert.True(entry.Reported);

        var call = Assert.Single(t.Runner.Calls);
        Assert.True(call.ParamsFileExisted);
        Assert.Equal("""{"clear_queue":true}""", call.ParamsJson);
        Assert.Equal(TimeSpan.FromSeconds(120), call.Request.Timeout);
        Assert.Equal(t.Rig.Paths.Tmp, call.Request.TempDirectory);
        var stored = Path.Combine(t.Rig.Paths.Tools, "printer.spooler_reset", "1", "run.ps1");
        Assert.Equal(stored, call.Request.ScriptPath);
        Assert.Equal(Path.GetDirectoryName(stored), call.Request.WorkingDirectory);
        Assert.Equal(sha, Itcc.Shared.Sha256.Hex(File.ReadAllBytes(stored)));
        Assert.Empty(Directory.GetDirectories(t.Rig.Paths.Tmp));            // the run folder (params file) is removed

        var (_, progress) = Assert.Single(t.Server.Progress);
        Assert.Equal(10, (int)progress["percent"]!);
        Assert.Equal("starting", (string)progress["message"]!);
        var (_, log) = Assert.Single(t.Server.Logs);
        Assert.Contains("ITCC_RESULT", (string)log["stdout"]!);
        Assert.Equal("a warning\n", (string)log["stderr"]!);
        Assert.Equal(0, (int)log["exit_code"]!);
        Assert.Empty(t.Server.Problems);

        // The same version again: the cached script is used, not downloaded again.
        await t.RunAsync(t.Job(12, "printer.spooler_reset"));
        Assert.Single(t.Server.Requests, r => r.Path.StartsWith("/agent/v1/tools/", StringComparison.Ordinal));
        Assert.Equal(2, t.Runner.Calls.Count);
    }

    [Fact]
    public async Task Service_param_verify_and_a_failed_check_is_still_succeeded_with_ok_false()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("sys.restart_service", paramsSchema: Obj("""{"type":"object","properties":{"service":{"enum":["Spooler","BITS"]}},"required":["service"],"additionalProperties":false}"""),
            verify: Obj("""{"kind":"service_state","service_param":"service","state":"Running"}"""));
        t.Probes.Services["BITS"] = "Stopped";
        var (result, _) = await t.RunAsync(t.Job(13, "sys.restart_service", parameters: Obj("""{"service":"BITS"}""")));
        Assert.Equal("succeeded", (string)result!["status"]!);              // it ran; the server turns ok:false into verify_failed
        Assert.False((bool)result["verify"]!["ok"]!);
        Assert.Equal("service BITS is Stopped, expected Running", (string)result["verify"]!["detail"]!);
    }

    [Fact]
    public async Task Verify_none_sends_no_verify_and_output_schema_kind_checks_the_result()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("net.flush_dns");
        t.AddTool("diag.services", verify: Obj("""{"kind":"output_schema"}"""),
            outputSchema: Obj("""{"type":"object","properties":{"ok":{"type":"boolean"},"services":{"type":"array"}},"required":["ok","services"],"additionalProperties":true}"""));
        var (flush, _) = await t.RunAsync(t.Job(14, "net.flush_dns"));
        Assert.Equal("succeeded", (string)flush!["status"]!);
        Assert.False(flush.ContainsKey("verify"));                          // Succeeded, not Verified

        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"services":[]}""")));
        var (diag, _) = await t.RunAsync(t.Job(15, "diag.services"));
        Assert.True((bool)diag!["verify"]!["ok"]!);
        Assert.Contains("matches output_schema", (string)diag["verify"]!["detail"]!);
    }

    [Fact]
    public async Task Exit_2_is_a_handled_failure_with_the_tools_own_error()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("sys.cleanup_temp", verify: SpoolerVerify);
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(2, FakeProcessRunner.Result("""{"ok":false,"error":"bad_param","message":"older_than_hours must be from 1 to 720"}""")));
        var (result, _) = await t.RunAsync(t.Job(16, "sys.cleanup_temp"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("exit_2: bad_param: older_than_hours must be from 1 to 720", (string)result["error"]!);
        Assert.Equal(2, (int)result["exit_code"]!);
        Assert.False((bool)result["output"]!["ok"]!);
        Assert.False(result.ContainsKey("verify"));                          // nothing is verified after a failure
        Assert.Single(t.Server.Logs);
    }

    [Fact]
    public async Task Other_exit_codes_and_a_missing_result_line_fail()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.network");
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(1, "boom\n", "Exception: something\n"));
        var (crashed, _) = await t.RunAsync(t.Job(17, "diag.network"));
        Assert.Equal("exit_1", (string)crashed!["error"]!);
        Assert.Equal(1, (int)crashed["exit_code"]!);

        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, "no result printed\n"));
        var (silent, _) = await t.RunAsync(t.Job(18, "diag.network"));
        Assert.Equal("failed", (string)silent!["status"]!);
        Assert.StartsWith("bad_result: no ITCC_RESULT line", (string)silent["error"]!);

        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, "ITCC_RESULT {\"ok\":tru\n"));
        var (broken, _) = await t.RunAsync(t.Job(19, "diag.network"));
        Assert.StartsWith("bad_result: the ITCC_RESULT line is not valid JSON", (string)broken!["error"]!);
    }

    [Fact]
    public async Task Timeout_fails_with_timeout()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.events_summary", timeoutS: 30);
        t.Runner.Handler = (_, _) => Task.FromResult(new ProcessOutcome { TimedOut = true, Stdout = "partial\n", Duration = TimeSpan.FromSeconds(30) });
        var (result, _) = await t.RunAsync(t.Job(20, "diag.events_summary"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("timeout: still running after 30 s", (string)result["error"]!);
        Assert.Null(result["exit_code"]);
        Assert.Equal("partial\n", (string)Assert.Single(t.Server.Logs).Body["stdout"]!);
    }

    [Fact]
    public async Task Job_past_not_after_expires_without_running()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.disk_space");
        var (result, entry) = await t.RunAsync(t.Job(21, "diag.disk_space", notAfter: "2026-01-01T00:00:00Z"));
        Assert.Equal("expired", (string)result!["status"]!);
        Assert.StartsWith("not_after_passed", (string)result["error"]!);
        Assert.Null(result["started_at"]);
        Assert.Null(entry.StartedAt);
        Assert.Empty(t.Runner.Calls);
        Assert.Empty(t.Server.Progress);
    }

    [Fact]
    public async Task User_tools_with_nobody_signed_in_are_declined_and_the_manifest_decides_run_as()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("office.reset_profile", runAs: "user");
        var (byJob, _) = await t.RunAsync(t.Job(22, "office.reset_profile", runAs: "user"));
        Assert.Equal("declined_by_user", (string)byJob!["status"]!);
        Assert.StartsWith("no_user", (string)byJob["error"]!);
        // The job claims system, but the signed manifest says user: the manifest wins.
        var (byManifest, _) = await t.RunAsync(t.Job(23, "office.reset_profile", runAs: "system"));
        Assert.StartsWith("no_user", (string)byManifest!["error"]!);

        // Consent with nobody to ask: a tool that does not need a user runs, and the result says nobody was asked.
        t.AddTool("diag.printers");
        var (consent, _) = await t.RunAsync(t.Job(24, "diag.printers", consent: new JsonObject { ["required"] = true, ["text"] = "May we?" }));
        Assert.Equal("succeeded", (string)consent!["status"]!);
        Assert.Equal("no_user", (string?)consent["consent"]!["answer"]);
        Assert.Single(t.Runner.Calls);
    }

    [Fact]
    public async Task Run_as_both_with_nobody_signed_in_runs_the_system_part_and_says_so_in_the_log()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("sys.cleanup_temp", runAs: "both");
        var (result, _) = await t.RunAsync(t.Job(25, "sys.cleanup_temp", runAs: "both"));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Contains("user part nobody is signed in", (string)Assert.Single(t.Server.Logs).Body["stderr"]!);
    }

    [Fact]
    public async Task Bad_output_schema_fails_with_output_schema()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("printer.spooler_reset", verify: SpoolerVerify,
            outputSchema: Obj("""{"type":"object","properties":{"ok":{"type":"boolean"},"spooler_state":{"type":"string"}},"required":["ok","spooler_state"],"additionalProperties":true}"""));
        t.Probes.Services["Spooler"] = "Running";
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"jobs_cleared":"three"}""")));
        var (result, _) = await t.RunAsync(t.Job(26, "printer.spooler_reset"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("output_schema: spooler_state: is required", (string)result["error"]!);
        Assert.False(result.ContainsKey("verify"));
    }

    [Fact]
    public async Task Params_are_checked_again_on_the_agent()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("printer.spooler_reset", paramsSchema: SpoolerParams);
        var (result, _) = await t.RunAsync(t.Job(27, "printer.spooler_reset", parameters: Obj("""{"clear_queue":"yes","path":"C:\\"}""")));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("bad_params: clear_queue: must be true or false; path: is not allowed", (string)result["error"]!);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Tool_not_in_the_signed_manifest_or_with_another_sha256_is_refused_after_one_refresh()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.updates_status");
        var (missing, _) = await t.RunAsync(t.Job(28, "diag.updates_status", version: "2", sha: new string('a', 64)));
        Assert.StartsWith("tool_not_in_manifest:", (string)missing!["error"]!);
        Assert.Single(t.Server.RequestsTo("/agent/v1/manifest"));

        var (otherSha, _) = await t.RunAsync(t.Job(29, "diag.updates_status", sha: new string('b', 64)));
        Assert.StartsWith("tool_not_in_manifest: the job's sha256", (string)otherSha!["error"]!);
        Assert.Equal(2, t.Server.RequestsTo("/agent/v1/manifest").Count());
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Script_whose_bytes_do_not_match_the_manifest_is_never_stored_or_run()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.security_status");
        t.Server.ToolScripts[("diag.security_status", "1")] = Encoding.ASCII.GetBytes("Remove-Item C:\\ -Recurse\r\n");
        var (result, _) = await t.RunAsync(t.Job(30, "diag.security_status", sha: t.Server.ManifestTools[0]!["sha256"]!.GetValue<string>()));
        Assert.StartsWith("sha256_mismatch:", (string)result!["error"]!);
        Assert.False(File.Exists(Path.Combine(t.Rig.Paths.Tools, "diag.security_status", "1", "run.ps1")));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Lease_lost_on_the_result_stops_resending()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.office_config");
        t.Server.Override = r => r.Path.EndsWith("/result", StringComparison.Ordinal)
            ? new FakeResponse(409, new JsonObject { ["error"] = new JsonObject { ["code"] = "lease_lost", ["message"] = "moved on" } })
            : null;
        var (_, entry) = await t.RunAsync(t.Job(31, "diag.office_config"));
        Assert.Equal(JournalStates.Finished, entry.State);
        Assert.True(entry.Reported);                                         // dropped for good
        Assert.Single(t.Server.RequestsTo("/agent/v1/jobs/31/result"));
        Assert.Equal(0, await t.Rig.Parts.Poller.FlushAsync(CancellationToken.None));
        Assert.Single(t.Server.RequestsTo("/agent/v1/jobs/31/result"));
    }

    [Fact]
    public async Task Lease_lost_before_the_start_means_the_tool_is_not_run()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.office_config");
        t.Server.LeaseLost = true;
        var (_, entry) = await t.RunAsync(t.Job(32, "diag.office_config"));
        Assert.Empty(t.Runner.Calls);
        Assert.True(entry.Reported);
        Assert.StartsWith("lease_lost", entry.Result!.Error);
        Assert.Empty(t.Server.RequestsTo("/agent/v1/jobs/32/result"));
    }

    [Fact]
    public async Task Result_is_resent_until_taken_and_a_resend_is_a_duplicate()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.disk_space");
        var failures = 0;
        t.Server.Override = r => r.Path.EndsWith("/result", StringComparison.Ordinal) && failures++ < 4 ? new FakeResponse(503) : null;
        var (result, entry) = await t.RunAsync(t.Job(33, "diag.disk_space"));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.True(entry.Reported);
        Assert.Equal(5, t.Server.RequestsTo("/agent/v1/jobs/33/result").Count());

        // The same body again (e.g. after a restart lost the "reported" mark) is acknowledged as a duplicate.
        var again = await t.Rig.Parts.Api.PostJobResultAsync("33", entry.Result!, CancellationToken.None);
        Assert.Equal(200, again.Status);
        Assert.Contains("duplicate", Encoding.UTF8.GetString(again.Body));
    }

    [Fact]
    public async Task Huge_output_is_capped_and_the_log_fits_256_KB()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.events_summary");
        var noisy = string.Concat(Enumerable.Repeat("é line of output that goes on and on\n", 12_000));       // ~460 KB of UTF-8
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, noisy + FakeProcessRunner.Result("""{"ok":true,"n":1}"""), new string('e', 200_000)));
        var (result, _) = await t.RunAsync(t.Job(34, "diag.events_summary"));
        Assert.Equal("succeeded", (string)result!["status"]!);              // the result line (last) survived the cut
        Assert.Equal(1, (int)result["output"]!["n"]!);
        var log = Assert.Single(t.Server.Logs).Body;
        var stdout = (string)log["stdout"]!;
        var stderr = (string)log["stderr"]!;
        Assert.True(Encoding.UTF8.GetByteCount(stdout) + Encoding.UTF8.GetByteCount(stderr) <= LogText.MaxLogBytes);
        Assert.Contains("cut here", stdout);
        Assert.Contains("ITCC_RESULT", stdout);
        Assert.Contains("stdout was longer than 256 K characters", stderr);
        Assert.StartsWith("é line of output", stdout);                       // and the start is kept too
    }

    [Fact]
    public async Task A_crash_between_started_and_finished_is_reported_interrupted_after_the_restart()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("sys.cleanup_temp");
        using var stop = new CancellationTokenSource();
        t.Runner.Handler = (_, _) =>
        {
            stop.Cancel();                                                   // the agent is stopped while the tool runs
            throw new OperationCanceledException(stop.Token);
        };
        t.Server.OfferedJob = t.Job(35, "sys.cleanup_temp", attempt: 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.Rig.Parts.Poller.PollOnceAsync(stop.Token));
        t.Server.OfferedJob = null;
        Assert.Equal(JournalStates.Started, t.Rig.Parts.Journal.Get("35")!.State);
        Assert.Empty(t.Server.Results);

        // Restart: a new journal over the same folder, recovered by the poller.
        var recovered = await t.Rig.Parts.Poller.RecoverAsync(CancellationToken.None);
        Assert.Equal("35", Assert.Single(recovered).JobId);
        var (_, body) = Assert.Single(t.Server.Results);
        Assert.Equal("interrupted", (string)body["status"]!);
        Assert.Equal(2, (int)body["attempt"]!);
        Assert.NotNull(body["started_at"]);
    }

    [Fact]
    public async Task Native_inventory_tool_returns_section_hashes()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.inventory_full", kind: "native", verify: Obj("""{"kind":"output_schema"}"""));
        t.AddTool("diag.nothing_like_this", kind: "native");
        var (result, _) = await t.RunAsync(t.Job(36, "diag.inventory_full", kind: "native"));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(10, result["output"]!["sections"]!.AsObject().Count);
        Assert.Equal(10, (int)result["output"]!["summary"]!["sections_collected"]!);
        Assert.True((bool)result["verify"]!["ok"]!);
        Assert.Empty(t.Server.Logs);                                         // no process, no log
        var (unknown, _) = await t.RunAsync(t.Job(37, "diag.nothing_like_this", kind: "native"));
        Assert.StartsWith("unknown_native_tool", (string)unknown!["error"]!);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Jobs_run_together_but_never_two_in_one_lane()
    {
        // 16 Dec 2026 (JobLanes): plain jobs run side by side; two installers (install lane) one after the other; an exclusive job alone.
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.services");
        t.AddTool("office.update_now");
        t.AddTool("sys.reboot");
        var release = new TaskCompletionSource();
        var running = new List<string>();
        var seen = new List<string[]>();                                   // who ran beside whom, as each run starts
        t.Runner.Handler = async (request, _) =>
        {
            var tool = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(request.ScriptPath)))!;
            lock (running) { running.Add(tool); seen.Add([.. running]); }
            await release.Task;
            lock (running) running.Remove(tool);
            return FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}"""));
        };
        var jobs = new (int Id, string Tool)[] { (38, "office.update_now"), (39, "office.update_now"), (42, "diag.services"), (43, "diag.services"), (44, "sys.reboot") };
        foreach (var (id, tool) in jobs) t.Rig.Parts.Journal.Lease(id.ToString(), 1, tool);
        var runs = jobs.Select(j => t.Rig.Parts.Runner.RunJobAsync(System.Text.Json.JsonSerializer.Deserialize(
            new JsonObject { ["job"] = t.Job(j.Id, j.Tool) }.ToJsonString(), Itcc.Shared.Protocol.ProtocolJson.Default.JobEnvelope)!.Job!, 1, CancellationToken.None)).ToList();
        await WaitUntil(() => t.Runner.Running == 3);                      // one installer and the two checks (3 places)
        await Task.Delay(100);
        Assert.Equal(3, t.Runner.Running);
        release.SetResult();
        await Task.WhenAll(runs);
        Assert.Equal(5, t.Runner.Calls.Count);
        Assert.Equal(3, t.Runner.MaxRunning);
        Assert.All(seen, s => Assert.True(s.Count(x => x == "office.update_now") <= 1, string.Join(",", s)));
        Assert.Contains(seen, s => s.Length == 1 && s[0] == "sys.reboot");             // the exclusive job ran alone
        Assert.DoesNotContain(seen, s => s.Contains("sys.reboot") && s.Length > 1);
        Assert.Equal(5, t.Server.Results.Count);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task After_a_job_the_poller_asks_again_at_once()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.services");
        t.Rig.Parts.Settings.Update(s => s.DeviceStatus = Itcc.Shared.Protocol.DeviceStatuses.Active);
        using var stop = new CancellationTokenSource();
        var polls = 0;
        var job = t.Job(41, "diag.services");
        t.Server.Override = r =>
        {
            if (r.Path != "/agent/v1/jobs/next") return null;
            polls++;
            if (polls == 1) return new FakeResponse(200, new JsonObject { ["job"] = job.DeepClone() });
            // The job runs beside the polls (16 Dec 2026): let it report before the poller is stopped.
            if (polls >= 3 && SpinWait.SpinUntil(() => t.Server.Results.Count > 0, 10_000)) stop.Cancel();
            return new FakeResponse(204);
        };
        t.Rig.Delay.Waits.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.Rig.Parts.Poller.RunAsync(stop.Token));
        Assert.Single(t.Server.Results);
        // Poll 1 ran a job: no wait before poll 2. Poll 2 found nothing at once: one wait of about poll_wait_s before poll 3.
        Assert.Single(t.Rig.Delay.Waits, w => w.TotalSeconds > 20);
    }

    [Fact]
    public async Task The_poller_takes_another_job_while_one_runs()
    {
        // 16 Dec 2026: the poller tells the server how many jobs it runs at once and asks again while a long one runs.
        using var t = await ToolRig.CreateAsync();
        t.AddTool("office.update_now");
        t.AddTool("diag.services");
        t.Rig.Parts.Settings.Update(s => s.DeviceStatus = Itcc.Shared.Protocol.DeviceStatuses.Active);
        var release = new TaskCompletionSource();
        t.Runner.Handler = async (request, _) =>
        {
            if (request.ScriptPath.Contains("office.update_now", StringComparison.Ordinal)) await release.Task;
            return FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}"""));
        };
        using var stop = new CancellationTokenSource();
        var polls = 0;
        var queries = new List<string>();
        var install = t.Job(45, "office.update_now");
        var check = t.Job(46, "diag.services");
        t.Server.Override = r =>
        {
            if (r.Path != "/agent/v1/jobs/next") return null;
            lock (queries) queries.Add(r.Query);
            polls++;
            if (polls == 1) return new FakeResponse(200, new JsonObject { ["job"] = install.DeepClone() });
            if (polls == 2) return new FakeResponse(200, new JsonObject { ["job"] = check.DeepClone() });
            // The check finishes while the install still runs; then the install is let go and the poller stopped.
            if (SpinWait.SpinUntil(() => t.Server.Results.Any(x => x.JobId == "46"), 10_000))
            {
                Assert.DoesNotContain(t.Server.Results, x => x.JobId == "45");
                release.TrySetResult();
                if (SpinWait.SpinUntil(() => t.Server.Results.Any(x => x.JobId == "45"), 10_000)) stop.Cancel();
            }
            return new FakeResponse(204);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.Rig.Parts.Poller.RunAsync(stop.Token));
        Assert.Equal(2, t.Server.Results.Count);
        Assert.Equal(2, t.Runner.MaxRunning);
        Assert.All(queries, q => Assert.Contains("slots=3", q));
    }

    [Fact]
    public async Task Runner_unavailable_fails_before_starting()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.services");
        t.Runner.Unavailable = "pwsh was not found";
        var (result, entry) = await t.RunAsync(t.Job(40, "diag.services"));
        Assert.Equal("runner_unavailable: pwsh was not found", (string)result!["error"]!);
        Assert.Null(entry.StartedAt);
    }

    // ---- the server's lease (itcc/server/modules/jobs: lease_until = leased + timeout_s + 60 s; progress does not move it) ----

    [Fact]
    public async Task A_run_is_cut_to_what_is_left_of_the_lease_never_lengthened()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("diag.services", timeoutS: 3600);                        // the signed manifest's limit
        // The offer says 100 s (the server leased it for 100 + 60 s): the run may take at most what is left, less 20 s for the result.
        await t.RunAsync(t.Job(60, "diag.services", timeoutS: 100));
        Assert.InRange(t.Runner.Calls[^1].Request.Timeout.TotalSeconds, 130, 140);
        // The same as the manifest: the lease has the 60 s grace, so the manifest's limit stands.
        await t.RunAsync(t.Job(61, "diag.services", timeoutS: 3600));
        Assert.Equal(3600, t.Runner.Calls[^1].Request.Timeout.TotalSeconds);
        // An offer that says more than the signed manifest never lengthens the run (the offer is not signed).
        await t.RunAsync(t.Job(62, "diag.services", timeoutS: 7200));
        Assert.Equal(3600, t.Runner.Calls[^1].Request.Timeout.TotalSeconds);

        // Time spent before the run (consent, downloads) comes out of it: no grace and no margin = less than the full limit.
        using var tight = await ToolRig.CreateAsync(settings: new ToolRunnerSettings { LeaseGrace = TimeSpan.Zero, ResultMargin = TimeSpan.Zero });
        tight.AddTool("diag.services", timeoutS: 120);
        await tight.RunAsync(tight.Job(63, "diag.services", timeoutS: 120));
        Assert.InRange(tight.Runner.Calls[^1].Request.Timeout.TotalSeconds, 110, 119);
        // Never under the runner's minimum.
        await tight.RunAsync(tight.Job(64, "diag.services", timeoutS: 1));
        Assert.Equal(ToolRunnerSettings.MinTimeout, tight.Runner.Calls[^1].Request.Timeout);
    }

    /// <summary>The keep-alive on a manual clock (ManualTime): each 100 ms step while the "process" runs gives one repeat.</summary>
    [Fact]
    public async Task A_long_run_posts_its_last_progress_again_while_it_goes_on()
    {
        var time = new ManualTime();
        var every = TimeSpan.FromMilliseconds(100);
        using var t = await ToolRig.CreateAsync(settings: new ToolRunnerSettings { ProgressKeepAlive = every, KeepAliveTime = time });
        t.AddTool("office.install_long");
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Runner.Handler = async (_, ct) =>
        {
            await finish.Task.WaitAsync(ct);
            return FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}"""));
        };
        var running = Task.Run(() => t.RunAsync(t.Job(65, "office.install_long")));
        try
        {
            await Eventually.TrueAsync(() => t.Runner.Running == 1 && t.Server.ProgressOf("65").Count == 1 && time.Armed > 0, "the run to start");
            for (var step = 1; step <= 3; step++)
            {
                time.Advance(every);
                await Eventually.TrueAsync(() => t.Server.ProgressOf("65").Count == 1 + step, $"keep-alive {step}");
            }
        }
        finally
        {
            finish.TrySetResult();
        }
        var (result, _) = await running;
        Assert.Equal("succeeded", (string)result!["status"]!);
        var posts = t.Server.ProgressOf("65");
        Assert.Equal("starting", (string)posts[0]["message"]!);
        Assert.Equal(4, posts.Count);
        Assert.All(posts.Skip(1), p =>
        {
            Assert.Equal(10, (int)p["percent"]!);
            Assert.Equal("starting (still running, under a minute)", (string)p["message"]!);
            Assert.Equal(1, (int)p["attempt"]!);
        });
        time.Advance(TimeSpan.FromMinutes(10));                              // the run is over: nothing more
        await Task.Delay(50);
        Assert.Equal(4, t.Server.ProgressOf("65").Count);
        Assert.Equal("result", t.Server.JobPostsInOrder("65")[^1]);

        // A quick run posts nothing more; the default is every 4 minutes on the real clock.
        Assert.Equal(TimeSpan.FromMinutes(4), new ToolRunnerSettings().ProgressKeepAlive);
        Assert.Same(TimeProvider.System, new ToolRunnerSettings().KeepAliveTime);
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}""")));
        await t.RunAsync(t.Job(66, "office.install_long"));
        Assert.Single(t.Server.ProgressOf("66"));
    }

    [Fact]
    public async Task Keep_alive_stops_when_the_server_no_longer_holds_the_attempt()
    {
        var time = new ManualTime();
        var every = TimeSpan.FromMilliseconds(50);
        using var t = await ToolRig.CreateAsync(settings: new ToolRunnerSettings { ProgressKeepAlive = every, KeepAliveTime = time });
        t.AddTool("office.install_long");
        var posts = 0;
        t.Server.Override = r =>
        {
            if (!r.Path.EndsWith("/progress", StringComparison.Ordinal)) return null;
            return Interlocked.Increment(ref posts) == 1 ? null : new FakeResponse(409, new JsonObject { ["error"] = new JsonObject { ["code"] = "lease_lost" } });
        };
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Runner.Handler = async (_, ct) =>
        {
            await finish.Task.WaitAsync(ct);
            return FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}"""));
        };
        var running = Task.Run(() => t.RunAsync(t.Job(67, "office.install_long")));
        try
        {
            await Eventually.TrueAsync(() => t.Runner.Running == 1 && Volatile.Read(ref posts) == 1 && time.Armed > 0, "the run to start");
            time.Advance(every);
            await Eventually.TrueAsync(() => Volatile.Read(ref posts) == 2 && time.Armed == 0, "the keep-alive answered 409 and stopped");
            time.Advance(every * 10);                                         // stopped: no more posts
            await Task.Delay(50);
        }
        finally
        {
            finish.TrySetResult();
        }
        await running;
        Assert.Equal(2, Volatile.Read(ref posts));                          // "starting", one keep-alive answered 409, then none
        Assert.Single(t.Runner.Calls);                                       // the run itself went on
    }
}
