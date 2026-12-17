// The tool runner with the helper (task 1.1), end to end against the fake server with a fake helper attached over a
// real pipe: run_as user through the helper (stdout parsed, params carry itcc_phase), run_as both (two phases in one
// result), consent (allow carries evidence and a toast; deny / timeout / nobody are declined_by_user and nothing runs),
// no user (run_as user and needs_user tools are declined no_user, others run without asking), target_sid, and a user
// whose helper is not there (helper_unavailable).
using System.Text.Json.Nodes;
using Itcc.Agent.Sessions;
using Itcc.Agent.Tools;
using Itcc.Shared.Helper;

namespace Itcc.Agent.Tests;

public class ToolRunnerHelperTests
{
    private static readonly UserSession Alex = TestSessions.Console();
    private static readonly UserSession Sam = TestSessions.Remote();
    private static readonly ToolRunnerSettings Fast = new() { HelperAttachWait = TimeSpan.FromMilliseconds(300) };

    private static JsonObject Consent(string text = "May we empty your recycle bin? It takes a few seconds.", int timeoutS = 120) =>
        new() { ["required"] = true, ["title"] = "Free up space", ["text"] = text, ["timeout_s"] = timeoutS };

    /// <summary>A ToolRig whose hub knows <paramref name="sessions"/> and has a fake helper attached for the first one (with the rig's FakeProcessRunner).</summary>
    private static async Task<(ToolRig Tools, HelperPair? Pair)> RigAsync(FakeHelperUi? ui = null, params UserSession[] sessions)
    {
        var t = await ToolRig.CreateAsync(settings: Fast);
        t.Rig.Parts.Helpers.UpdateSessions(sessions);
        HelperPair? pair = null;
        if (sessions.Length > 0)
        {
            pair = await HelperPair.StartAsync(sessions[0], ui, t.Runner);
            t.Rig.Parts.Helpers.Register(pair.Server);
        }
        return (t, pair);
    }

    [Fact]
    public async Task A_user_tool_runs_through_the_helper_and_its_result_is_parsed()
    {
        var (t, pair) = await RigAsync(null, Alex);
        using var _t = t;
        await using var _p = pair;
        var sha = t.AddTool("office.reset_profile", runAs: "user",
            paramsSchema: JsonNode.Parse("""{"type":"object","properties":{"profile":{"type":"string"}},"additionalProperties":false}""")!.AsObject());
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"profile":"Outlook"}""")));

        var (result, entry) = await t.RunAsync(t.Job(40, "office.reset_profile", runAs: "user", parameters: new JsonObject { ["profile"] = "Outlook" }));

        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal("""{"ok":true,"profile":"Outlook"}""", result["output"]!.ToJsonString());
        Assert.Null(result["consent"]);
        var call = Assert.Single(t.Runner.Calls);
        Assert.Equal(System.Text.Encoding.ASCII.GetString(t.Server.ToolScripts[("office.reset_profile", "1")]), call.Script);
        Assert.Equal("""{"profile":"Outlook","itcc_phase":"user"}""", call.ParamsJson);
        Assert.EndsWith("usertemp", call.Request.TempDirectory);             // the user's own TEMP, not the agent's tmp
        Assert.Contains("through the ITCC helper", (string)Assert.Single(t.Server.Logs).Body["stderr"]!);
        Assert.Equal(Shared.Journal.JournalStates.Finished, entry.State);
        Assert.NotEmpty(sha);
    }

    [Fact]
    public async Task Run_as_both_runs_the_system_part_then_the_user_part()
    {
        var (t, pair) = await RigAsync(null, Alex);
        using var _t = t;
        await using var _p = pair;
        t.AddTool("sys.cleanup_temp", runAs: "both");
        t.Runner.Handler = (req, _) =>
        {
            var user = File.ReadAllText(req.ParamsFile).Contains("itcc_phase", StringComparison.Ordinal);
            return Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result(user ? """{"ok":true,"ran_as":"user","bytes_freed":10}""" : """{"ok":true,"ran_as":"system","bytes_freed":500}""")));
        };

        var (result, _) = await t.RunAsync(t.Job(41, "sys.cleanup_temp", runAs: "both"));

        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(2, t.Runner.Calls.Count);
        Assert.Equal("{}", t.Runner.Calls[0].ParamsJson);                                   // SYSTEM part: no itcc_phase
        Assert.Equal("""{"itcc_phase":"user"}""", t.Runner.Calls[1].ParamsJson);
        var output = result["output"]!.AsObject();
        Assert.True((bool)output["ok"]!);
        Assert.Equal("system", (string?)output["phases"]!["system"]!["ran_as"]);
        Assert.Equal("user", (string?)output["phases"]!["user"]!["ran_as"]);
        var log = (string)Assert.Single(t.Server.Logs).Body["stdout"]!;
        Assert.Contains("[itcc-agent: SYSTEM part]", log);
        Assert.Contains("[itcc-agent: user part]", log);
    }

    [Fact]
    public async Task Run_as_both_with_nobody_signed_in_runs_the_system_part_only()
    {
        var (t, _) = await RigAsync(null);
        using var _t = t;
        t.AddTool("sys.cleanup_temp", runAs: "both");
        var (result, _) = await t.RunAsync(t.Job(42, "sys.cleanup_temp", runAs: "both"));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Single(t.Runner.Calls);
        Assert.Null(result["output"]!["phases"]!["user"]);
        Assert.StartsWith("skipped: nobody is signed in", (string)result["output"]!["user_phase"]!);
    }

    [Fact]
    public async Task A_failing_user_part_fails_the_job()
    {
        var (t, pair) = await RigAsync(null, Alex);
        using var _t = t;
        await using var _p = pair;
        t.AddTool("sys.cleanup_temp", runAs: "both");
        t.Runner.Handler = (req, _) => Task.FromResult(File.ReadAllText(req.ParamsFile).Contains("itcc_phase", StringComparison.Ordinal)
            ? FakeProcessRunner.Exit(2, FakeProcessRunner.Result("""{"ok":false,"error":"bin_locked","message":"in use"}"""))
            : FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}""")));
        var (result, _) = await t.RunAsync(t.Job(43, "sys.cleanup_temp", runAs: "both"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.Equal("user_phase: exit_2: bin_locked: in use", (string)result["error"]!);
        Assert.False((bool)result["output"]!["ok"]!);
    }

    [Fact]
    public async Task Consent_allowed_runs_and_the_result_carries_the_answer()
    {
        var ui = new FakeHelperUi { Answer = ConsentAnswers.Allow };
        var (t, pair) = await RigAsync(ui, Alex);
        using var _t = t;
        await using var _p = pair;
        t.AddTool("diag.printers");

        var (result, _) = await t.RunAsync(t.Job(44, "diag.printers", consent: Consent(timeoutS: 90)));

        Assert.Equal("succeeded", (string)result!["status"]!);
        var consent = result["consent"]!.AsObject();
        Assert.Equal("allow", (string?)consent["answer"]);
        Assert.Equal(Alex.Sid, (string?)consent["sid"]);
        Assert.NotNull((string?)consent["at"]);
        var asked = Assert.Single(ui.Questions);
        Assert.Equal(("Free up space", TimeSpan.FromSeconds(90)), (asked.Title, asked.Timeout));
        Assert.Single(t.Runner.Calls);
        Assert.Contains(t.Server.Progress, p => (string?)p.Body["message"] == "asking the user");
        Assert.Equal(["consent_shown", "consent_answered"], t.Server.Events.Select(e => (string)e["kind"]!).Where(k => k.StartsWith("consent", StringComparison.Ordinal)));
        Assert.Equal("allow", (string?)t.Server.Events.Last()["data"]!["answer"]);
        for (var i = 0; i < 50 && ui.Toasts.Count == 0; i++) await Task.Delay(20);
        Assert.Equal(("Free up space", "Done."), Assert.Single(ui.Toasts));
    }

    [Theory]
    [InlineData(ConsentAnswers.Deny, "deny: the user chose Not now")]
    [InlineData(ConsentAnswers.Timeout, "timeout: the user did not answer within 120 s")]
    public async Task Consent_declined_or_unanswered_runs_nothing(string answer, string error)
    {
        var (t, pair) = await RigAsync(new FakeHelperUi { Answer = answer }, Alex);
        using var _t = t;
        await using var _p = pair;
        t.AddTool("diag.printers");
        var (result, entry) = await t.RunAsync(t.Job(45, "diag.printers", consent: Consent()));
        Assert.Equal("declined_by_user", (string)result!["status"]!);
        Assert.Equal(error, (string)result["error"]!);
        Assert.Equal(answer, (string?)result["consent"]!["answer"]);
        Assert.Null(result["started_at"]);
        Assert.Null(entry.StartedAt);
        Assert.Empty(t.Runner.Calls);
        Assert.Empty(t.Server.Logs);
    }

    [Fact]
    public async Task Consent_is_asked_again_for_every_job()
    {
        var ui = new FakeHelperUi { Answer = ConsentAnswers.Allow };
        var (t, pair) = await RigAsync(ui, Alex);
        using var _t = t;
        await using var _p = pair;
        t.AddTool("diag.printers");
        await t.RunAsync(t.Job(46, "diag.printers", consent: Consent()));
        ui.Answer = ConsentAnswers.Deny;
        var (second, _) = await t.RunAsync(t.Job(47, "diag.printers", consent: Consent()));
        Assert.Equal("declined_by_user", (string)second!["status"]!);
        Assert.Equal(2, ui.Questions.Count);
    }

    [Fact]
    public async Task With_nobody_signed_in_user_and_needs_user_tools_are_declined_no_user()
    {
        var (t, _) = await RigAsync(null);
        using var _t = t;
        t.AddTool("office.reset_profile", runAs: "user");
        var (user, _) = await t.RunAsync(t.Job(48, "office.reset_profile", runAs: "user"));
        Assert.Equal("declined_by_user", (string)user!["status"]!);
        Assert.StartsWith("no_user: nobody is signed in", (string)user["error"]!);
        Assert.Equal("no_user", (string?)user["consent"]!["answer"]);

        t.AddTool("fix.printer_readd", needsUser: true);
        var (needs, _) = await t.RunAsync(t.Job(49, "fix.printer_readd", consent: Consent()));
        Assert.Equal("declined_by_user", (string)needs!["status"]!);
        Assert.Contains("needs_user", (string)needs["error"]!);

        t.AddTool("net.flush_dns");                                         // needs_user false (the default): runs without asking
        var (runs, _) = await t.RunAsync(t.Job(50, "net.flush_dns", consent: Consent()));
        Assert.Equal("succeeded", (string)runs!["status"]!);
        Assert.Equal("no_user", (string?)runs["consent"]!["answer"]);
        Assert.Single(t.Runner.Calls);
    }

    [Fact]
    public async Task Target_sid_picks_the_reporters_session()
    {
        var ui = new FakeHelperUi { Answer = ConsentAnswers.Allow };
        var t = await ToolRig.CreateAsync(settings: Fast);
        using var _t = t;
        t.Rig.Parts.Helpers.UpdateSessions([Alex, Sam]);
        await using var console = await HelperPair.StartAsync(Alex, new FakeHelperUi { Answer = ConsentAnswers.Deny }, t.Runner);
        await using var remote = await HelperPair.StartAsync(Sam, ui, t.Runner);
        t.Rig.Parts.Helpers.Register(console.Server);
        t.Rig.Parts.Helpers.Register(remote.Server);
        t.AddTool("diag.printers");

        var (result, _) = await t.RunAsync(t.Job(51, "diag.printers", consent: Consent(), targetSid: Sam.Sid));

        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(Sam.Sid, (string?)result["consent"]!["sid"]);
        Assert.Single(ui.Questions);
        Assert.Empty(console.Ui.Questions);
        Assert.Single(t.Runner.Calls);
        // The named user is not signed in: a consent-only job asks the user at the console instead (planning/08 11.6),
        // here Alex, who says Not now; a user step is never run in someone else's session.
        var (absent, _) = await t.RunAsync(t.Job(52, "diag.printers", consent: Consent(), targetSid: "S-1-5-21-1000-2000-3000-4444"));
        Assert.Equal("declined_by_user", (string)absent!["status"]!);
        Assert.Equal(Alex.Sid, (string?)absent["consent"]!["sid"]);
        Assert.Single(console.Ui.Questions);
        t.AddTool("office.reset_profile", runAs: "user");
        var (notThere, _) = await t.RunAsync(t.Job(57, "office.reset_profile", runAs: "user", targetSid: "S-1-5-21-1000-2000-3000-4444"));
        Assert.Equal("declined_by_user", (string)notThere!["status"]!);
        Assert.Equal("S-1-5-21-1000-2000-3000-4444", (string?)notThere["consent"]!["sid"]);
        Assert.Single(t.Runner.Calls);
        var (bad, _) = await t.RunAsync(t.Job(53, "diag.printers", consent: Consent(), targetSid: "Administrator"));
        Assert.StartsWith("bad_target_sid", (string)bad!["error"]!);
    }

    [Fact]
    public async Task A_signed_in_user_without_a_helper_fails_helper_unavailable()
    {
        var t = await ToolRig.CreateAsync(settings: Fast);
        using var _t = t;
        t.Rig.Parts.Helpers.UpdateSessions([Alex]);                      // signed in, but no helper attached
        t.AddTool("office.reset_profile", runAs: "user");
        var (result, _) = await t.RunAsync(t.Job(54, "office.reset_profile", runAs: "user"));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("helper_unavailable", (string)result["error"]!);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task A_malformed_consent_request_is_refused()
    {
        var (t, _) = await RigAsync(null);
        using var _t = t;
        t.AddTool("diag.printers");
        var (result, _) = await t.RunAsync(t.Job(55, "diag.printers", consent: new JsonObject { ["required"] = true, ["title"] = "x" }));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("bad_consent: text", (string)result["error"]!);
        var (notRequired, _) = await t.RunAsync(t.Job(56, "diag.printers", consent: new JsonObject { ["required"] = false }));
        Assert.Equal("succeeded", (string)notRequired!["status"]!);
        Assert.Null(notRequired["consent"]);
    }

    [Fact]
    public async Task Run_tool_refuses_user_tools_and_runs_the_system_part_of_both()
    {
        using var t = await ToolRig.CreateAsync(settings: Fast);
        t.AddTool("office.reset_profile", runAs: "user");
        t.AddTool("sys.cleanup_temp", runAs: "both");
        var user = await t.Rig.Parts.Runner.RunLocalAsync("office.reset_profile", "1", null, online: true, CancellationToken.None);
        Assert.StartsWith("helper_needed", (string)user["error"]!);
        var both = await t.Rig.Parts.Runner.RunLocalAsync("sys.cleanup_temp", "1", null, online: true, CancellationToken.None);
        Assert.Equal("succeeded", (string)both["status"]!);
        Assert.Contains("run-tool runs only the SYSTEM part", (string)both["stderr"]!);
    }

    [Fact]
    public void Consent_requests_get_a_default_title_and_a_clamped_countdown()
    {
        var (consent, error) = ConsentRequest.From(new JsonObject { ["required"] = true, ["text"] = "May we?", ["timeout_s"] = 5 });
        Assert.Null(error);
        Assert.Equal((ConsentRequest.DefaultTitle, 10), (consent!.Title, consent.TimeoutS));      // clamped to 10..600
        Assert.Equal("GOLDNET IT Control Centre", ConsentRequest.DefaultTitle);
    }

    [Theory]
    [InlineData("R2", null, true)]                                                  // unset: R2 needs a user (the server's default)
    [InlineData("R1", null, false)]
    [InlineData("R2", false, false)]                                                // the signed value wins
    [InlineData("R1", true, true)]
    public void Needs_user_is_resolved_like_the_server_does(string tier, bool? needsUser, bool expected)
    {
        var entry = new JsonObject { ["name"] = "fix.thing", ["version"] = "1", ["tier"] = tier };
        if (needsUser is not null) entry["needs_user"] = needsUser.Value;
        Assert.Equal(expected, ManifestTool.From(entry)!.NeedsUser);
    }
}
