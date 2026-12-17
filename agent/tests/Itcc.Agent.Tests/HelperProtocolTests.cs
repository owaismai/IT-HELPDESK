// The agent-helper pipe: the frame codec (length prefix, 1 MB limit, malformed frames), strict message checks, the
// attach and consent HMAC proofs, and over real pipes: attach (good, wrong nonce, another user's SID, garbage), consent
// (allow, deny, timeout, no helper, helper gone), run_user_step with the FakeProcessRunner behind the fake helper,
// ping/pong detach, and staff links through the fake server.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Itcc.Agent.Sessions;
using Itcc.Shared;
using Itcc.Shared.Helper;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public class HelperProtocolTests
{
    private static readonly UserSession Alex = TestSessions.Console();

    // ---- frames ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_frame_is_a_little_endian_length_and_utf8_json()
    {
        var frame = HelperFrames.Encode(new JsonObject { ["type"] = "ping", ["id"] = "p1", ["text"] = "Zoë" });
        var body = Encoding.UTF8.GetString(frame, 4, frame.Length - 4);
        Assert.Equal("""{"type":"ping","id":"p1","text":"Zoë"}""", body);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), BinaryPrimitives.ReadInt32LittleEndian(frame));
        using var ms = new MemoryStream([.. frame, .. frame]);
        Assert.Equal("p1", (string?)(await HelperFrames.ReadAsync(ms, CancellationToken.None))!["id"]);
        Assert.NotNull(await HelperFrames.ReadAsync(ms, CancellationToken.None));
        Assert.Null(await HelperFrames.ReadAsync(ms, CancellationToken.None));          // clean end between frames
    }

    [Fact]
    public async Task Frames_over_1_MB_are_neither_written_nor_read()
    {
        Assert.Throws<HelperProtocolException>(() => HelperFrames.Encode(new JsonObject { ["text"] = new string('x', HelperFrames.MaxFrameBytes) }));
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, HelperFrames.MaxFrameBytes + 1);
        using var tooBig = new MemoryStream(prefix);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(tooBig, CancellationToken.None));
        using var zero = new MemoryStream(new byte[4]);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(zero, CancellationToken.None));
        BinaryPrimitives.WriteInt32LittleEndian(prefix, -5);
        using var negative = new MemoryStream(prefix);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(negative, CancellationToken.None));
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("\"text\"")]
    public async Task Malformed_frames_are_refused(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var frame = new byte[4 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, bytes.Length);
        bytes.CopyTo(frame, 4);
        using var ms = new MemoryStream(frame);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public async Task Cut_frames_and_bad_utf8_are_refused()
    {
        var frame = HelperFrames.Encode(new JsonObject { ["type"] = "ping", ["id"] = "p1" });
        using var cut = new MemoryStream(frame[..^3]);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(cut, CancellationToken.None));
        using var cutPrefix = new MemoryStream(frame[..2]);
        await Assert.ThrowsAsync<HelperProtocolException>(() => HelperFrames.ReadAsync(cutPrefix, CancellationToken.None));
        Assert.Throws<HelperProtocolException>(() => HelperFrames.Decode([0x7B, 0xFF, 0x7D]));
        var deep = new string('[', 40) + new string(']', 40);
        Assert.Throws<HelperProtocolException>(() => HelperFrames.Decode(Encoding.UTF8.GetBytes("{\"a\":" + deep + "}")));
    }

    // ---- message checks ----------------------------------------------------------------------------------------------------

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("""{"type":"run_user_step","id":"x","tool_name":"a","tool_version":"1","script":"s","script_sha256":"00","params_json":"{}","timeout_s":10}""", "may send")]
    [InlineData("""{"type":"hello","nonce":"x"}""", "may send")]
    [InlineData("""{"type":"launch_missiles"}""", "may send")]
    [InlineData("""{"id":"p1"}""", "needs a type")]
    [InlineData("""{"type":"ping","id":"p1","command":"cmd.exe"}""", "not allowed")]
    [InlineData("""{"type":"ping","id":"../../x"}""", "id must be")]
    [InlineData("""{"type":"consent_result","id":"c1","answer":"maybe","at":"2026-10-10T08:00:00Z","hmac":"0000000000000000000000000000000000000000000000000000000000000000"}""", "answer must be")]
    [InlineData("""{"type":"attached","sid":"S-1-5-21-1-2-3-1001","username":"u","session_id":"2","helper_version":"1","hmac":"0000000000000000000000000000000000000000000000000000000000000000"}""", "wrong kind")]
    [InlineData("""{"type":"attached","sid":"admin","username":"u","session_id":2,"helper_version":"1","hmac":"0000000000000000000000000000000000000000000000000000000000000000"}""", "sid must be")]
    [InlineData("""{"type":"attached","sid":"S-1-5-21-1-2-3-1001","username":"u\u0007","session_id":2,"helper_version":"1","hmac":"0000000000000000000000000000000000000000000000000000000000000000"}""", "username")]
    [InlineData("""{"type":"staff_token_request","id":"h1","page":"admin"}""", "page must be")]
    [InlineData("""{"type":"step_result","id":"s1","timed_out":true,"exit_code":0}""", "no exit code")]
    [InlineData("""{"type":"support_request","id":"s1","action":"run"}""", "action must be")]
    [InlineData("""{"type":"support_request","id":"s1","action":"on","minutes":5}""", "minutes")]
    [InlineData("""{"type":"support_request","id":"s1","action":"off","minutes":60}""", "minutes")]
    [InlineData("""{"type":"support_request","id":"s1","action":"on","note":"x\u0007"}""", "note")]
    [InlineData("""{"type":"support_request","id":"s1","action":"on","sid":"S-1-5-18"}""", "not allowed")]
    [InlineData("""{"type":"support_state","on":true,"required":true}""", "may send")]
    [InlineData("""{"type":"cloud_request","id":"c1","action":"delete"}""", "action must be")]
    [InlineData("""{"type":"cloud_request","id":"c1","action":"status","person":"x"}""", "only with join")]
    [InlineData("""{"type":"cloud_request","id":"c1","action":"join","person":"a\nb"}""", "person")]
    [InlineData("""{"type":"cloud_request","id":"c1","action":"join","device_status":"active"}""", "not allowed")]
    [InlineData("""{"type":"cloud_state","id":"c1","device_status":"active","cloud":true}""", "may send")]
    public void The_agent_accepts_only_the_helpers_fixed_messages(string json, string why)
    {
        var e = Assert.Throws<HelperProtocolException>(() => HelperMessages.Parse(Obj(json), fromHelper: true));
        Assert.Contains(why, e.Message);
    }

    [Fact]
    public void The_helper_checks_the_agents_messages_too()
    {
        Assert.Throws<HelperProtocolException>(() => HelperMessages.Parse(Obj("""{"type":"attached"}"""), fromHelper: false));
        Assert.Throws<HelperProtocolException>(() => HelperMessages.Parse(Obj("""{"type":"consent","id":"c1","title":"T","text":"x","timeout_s":5}"""), fromHelper: false));
        Assert.Throws<HelperProtocolException>(() => HelperMessages.Parse(Obj("""{"type":"run_user_step","id":"s1","tool_name":"a b","tool_version":"1","script":"x","script_sha256":"00","params_json":"{}","timeout_s":10}"""), fromHelper: false));
        var ok = HelperMessages.Parse(Obj("""{"type":"consent","id":"c1","title":"Reset Outlook","text":"May we?\nIt takes a minute.","timeout_s":120}"""), fromHelper: false);
        Assert.Equal(120, ok.TimeoutS);
    }

    // ---- proofs ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Attach_and_consent_proofs_depend_on_the_nonce_and_every_field()
    {
        var nonce = HelperProof.NewNonce();
        var other = HelperProof.NewNonce();
        Assert.Equal(43, nonce.Length);
        var good = HelperProof.Attached(nonce, Alex.Sid!, 2);
        Assert.Matches("^[0-9a-f]{64}$", good);
        Assert.True(HelperProof.Matches(good, HelperProof.Attached(nonce, Alex.Sid!, 2)));
        Assert.False(HelperProof.Matches(good, HelperProof.Attached(other, Alex.Sid!, 2)));
        Assert.False(HelperProof.Matches(good, HelperProof.Attached(nonce, Alex.Sid!, 3)));
        Assert.False(HelperProof.Matches(good, null));
        var allow = HelperProof.ConsentAnswer(nonce, "c1", "allow", "2026-10-10T08:00:00Z");
        Assert.NotEqual(allow, HelperProof.ConsentAnswer(nonce, "c1", "deny", "2026-10-10T08:00:00Z"));
        Assert.NotEqual(allow, HelperProof.ConsentAnswer(nonce, "c2", "allow", "2026-10-10T08:00:00Z"));
        Assert.NotEqual(allow, HelperProof.ConsentAnswer(nonce, "c1", "allow", "2026-10-10T08:00:01Z"));
        // Known value: HMAC-SHA256(key = 32 zero bytes, "attached|S-1-5-18|1"), so another implementation can check itself.
        var zero = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var hmac = new System.Security.Cryptography.HMACSHA256(new byte[32]);
        Assert.Equal(Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes("attached|S-1-5-18|1"))), HelperProof.Attached(zero, "S-1-5-18", 1));
    }

    // ---- attach over a real pipe -----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_helper_attaches_with_its_proof()
    {
        await using var pair = await HelperPair.StartAsync(Alex);
        Assert.True(pair.Server.IsAttached);
        Assert.Equal(Alex.Sid, pair.Server.Identity!.Sid);
        Assert.Equal("Test User 2", pair.Server.Identity.DisplayName);
        var hello = pair.Helper!.Connection.Hello!;
        Assert.Equal(7, hello.DeviceId);
        Assert.Equal("http://127.0.0.1:1", hello.ServerUrl);
    }

    private static async Task<(HelperPipeServer Server, Task Run, RawHelperClient Client, JsonObject Hello)> RawAsync(UserSession session, HelperPipeOptions? options = null)
    {
        var server = HelperPair.NewServer(session, options: options);
        server.ExpectClient(null);
        var run = Task.Run(() => server.RunAsync(CancellationToken.None));
        var client = await RawHelperClient.ConnectAsync(server.PipeName);
        var hello = (await client.ReadAsync())!;
        Assert.Equal("hello", (string?)hello["type"]);
        return (server, run, client, hello);
    }

    [Fact]
    public async Task An_attach_proven_with_another_nonce_is_refused()
    {
        var (server, run, client, _) = await RawAsync(Alex);
        await using var _c = client;
        await client.WriteAsync(RawHelperClient.Attached(Alex, HelperProof.NewNonce()));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(server.IsAttached);
        Assert.Contains("attach proof", server.DetachReason);
        Assert.False(await server.AttachedTask);
    }

    [Fact]
    public async Task A_helper_claiming_another_users_sid_or_session_is_refused()
    {
        var (server, run, client, hello) = await RawAsync(Alex);
        await using (client)
        {
            await client.WriteAsync(RawHelperClient.Attached(Alex, (string)hello["nonce"]!, sid: "S-1-5-21-1000-2000-3000-500"));
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("Windows says", server.DetachReason);
        }
        var (server2, run2, client2, hello2) = await RawAsync(Alex);
        await using (client2)
        {
            await client2.WriteAsync(RawHelperClient.Attached(Alex, (string)hello2["nonce"]!, sessionId: 5));
            await run2.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("session 5", server2.DetachReason);
        }
    }

    [Fact]
    public async Task Garbage_and_oversized_frames_close_the_pipe()
    {
        var (server, run, client, _) = await RawAsync(Alex);
        await using (client)
        {
            await client.WriteRawAsync([5, 0, 0, 0, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o']);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("not valid JSON", server.DetachReason);
        }
        var (server2, run2, client2, hello2) = await RawAsync(Alex);
        await using (client2)
        {
            await client2.WriteAsync(RawHelperClient.Attached(Alex, (string)hello2["nonce"]!));
            await server2.AttachedTask.WaitAsync(TimeSpan.FromSeconds(10));
            var prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, 2 * 1024 * 1024);
            await client2.WriteRawAsync(prefix);
            await run2.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("outside", server2.DetachReason);
            Assert.False(server2.IsAttached);
        }
    }

    [Fact]
    public async Task An_answer_to_nothing_asked_closes_the_pipe()
    {
        var (server, run, client, hello) = await RawAsync(Alex);
        await using var _c = client;
        var nonce = (string)hello["nonce"]!;
        await client.WriteAsync(RawHelperClient.Attached(Alex, nonce));
        await server.AttachedTask.WaitAsync(TimeSpan.FromSeconds(10));
        await client.WriteAsync(HelperMessages.ToJson(new HelperMessage
            { Type = HelperTypes.ConsentResult, Id = "c99", Answer = "allow", At = "2026-10-10T08:00:00Z", Hmac = HelperProof.ConsentAnswer(nonce, "c99", "allow", "2026-10-10T08:00:00Z") }));
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("answers nothing", server.DetachReason);
    }

    [Fact]
    public async Task Three_unanswered_pings_detach_the_helper()
    {
        var (server, run, client, hello) = await RawAsync(Alex, TestSessions.FastPipe(ping: TimeSpan.FromMilliseconds(100)));
        await using var _c = client;
        await client.WriteAsync(RawHelperClient.Attached(Alex, (string)hello["nonce"]!));
        await server.AttachedTask.WaitAsync(TimeSpan.FromSeconds(10));
        await run.WaitAsync(TimeSpan.FromSeconds(10));                  // the raw client never answers a ping
        Assert.Contains("3 pings", server.DetachReason);
        Assert.False(server.IsAttached);
    }

    [Fact]
    public async Task A_helper_that_answers_pings_stays_attached()
    {
        var ui = new FakeHelperUi();
        var server = HelperPair.NewServer(Alex, options: TestSessions.FastPipe(ping: TimeSpan.FromMilliseconds(100)));
        server.ExpectClient(null);
        var run = Task.Run(() => server.RunAsync(CancellationToken.None));
        await using var helper = await FakeHelper.ConnectAsync(server.PipeName, FakeHelper.Identity(Alex), ui);
        await server.AttachedTask.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(800);
        Assert.True(server.IsAttached);
        await server.DisposeAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await helper.Run.WaitAsync(TimeSpan.FromSeconds(10));           // the helper ends when the agent closes the pipe
    }

    // ---- consent -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ConsentAnswers.Allow)]
    [InlineData(ConsentAnswers.Deny)]
    [InlineData(ConsentAnswers.Timeout)]
    public async Task Consent_answers_come_back_signed(string answer)
    {
        var ui = new FakeHelperUi { Answer = answer };
        await using var pair = await HelperPair.StartAsync(Alex, ui);
        var outcome = await pair.Server.AskConsentAsync("Reset Outlook", "May we reset your Outlook profile?", 30, CancellationToken.None);
        Assert.Equal(answer, outcome.Answer);
        Assert.Equal(Alex.Sid, outcome.Sid);
        var q = Assert.Single(ui.Questions);
        Assert.Equal(("Reset Outlook", "May we reset your Outlook profile?", TimeSpan.FromSeconds(30)), (q.Title, q.Text, q.Timeout));
        var evidence = outcome.Evidence();
        Assert.Equal(answer, (string?)evidence["answer"]);
        Assert.Equal(Alex.Sid, (string?)evidence["sid"]);
        Assert.Matches("^\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ$", (string)evidence["at"]!);
    }

    [Fact]
    public async Task A_dialog_nobody_answers_times_out_on_the_helper()
    {
        var ui = new FakeHelperUi { Answer = null };
        await using var pair = await HelperPair.StartAsync(Alex, ui);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await pair.Server.AskConsentAsync("T", "x", 10, CancellationToken.None);  // helper: 10 s + 5 s grace
        Assert.Equal(ConsentAnswers.Timeout, outcome.Answer);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task No_helper_or_a_helper_that_leaves_means_no_user()
    {
        var server = HelperPair.NewServer(Alex);
        var notAttached = await server.AskConsentAsync("T", "x", 30, CancellationToken.None);
        Assert.Equal(ConsentAnswers.NoUser, notAttached.Answer);
        await server.DisposeAsync();

        var ui = new FakeHelperUi { Answer = null };
        await using var pair = await HelperPair.StartAsync(Alex, ui);
        var asking = pair.Server.AskConsentAsync("T", "x", 60, CancellationToken.None);
        while (ui.Questions.Count == 0) await Task.Delay(20);
        await pair.Helper!.DisposeAsync();                              // the user signs out mid-question
        var outcome = await asking.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ConsentAnswers.NoUser, outcome.Answer);
        Assert.Contains("left", outcome.Detail);
    }

    // ---- user steps ----------------------------------------------------------------------------------------------------

    private static UserStepRequest Step(string script, string? sha = null, string paramsJson = """{"itcc_phase":"user","scopes":["recycle_bin"]}""") =>
        new("12-1-user", "sys.cleanup_temp", "1", script, sha ?? Sha256.Hex(Encoding.UTF8.GetBytes(script)), paramsJson, 60);

    [Fact]
    public async Task A_user_step_runs_in_the_helper_and_its_output_comes_back()
    {
        var runner = new FakeProcessRunner { Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true,"ran_as":"user"}"""), "note")) };
        await using var pair = await HelperPair.StartAsync(Alex, runner: runner);
        var r = await pair.Server.RunUserStepAsync(Step("Emit-Result @{ ok = $true }\r\n"), CancellationToken.None);
        Assert.Null(r.Error);
        Assert.Equal(0, r.Outcome!.ExitCode);
        Assert.Equal("""{"ok":true,"ran_as":"user"}""", ResultParser.Parse(r.Outcome.Stdout).Output!.ToJsonString());
        Assert.Equal("note", r.Outcome.Stderr);
        var call = Assert.Single(runner.Calls);
        Assert.Equal("Emit-Result @{ ok = $true }\r\n", call.Script);
        Assert.Equal("""{"itcc_phase":"user","scopes":["recycle_bin"]}""", call.ParamsJson);
        Assert.Equal(TimeSpan.FromSeconds(60), call.Request.Timeout);
        Assert.EndsWith("usertemp", call.Request.TempDirectory);
        Assert.False(Directory.Exists(Path.GetDirectoryName(call.Request.ScriptPath)), "the run folder is deleted after the step");
    }

    [Fact]
    public async Task The_helper_refuses_a_script_whose_sha256_is_not_the_one_sent()
    {
        var runner = new FakeProcessRunner();
        await using var pair = await HelperPair.StartAsync(Alex, runner: runner);
        var r = await pair.Server.RunUserStepAsync(Step("Remove-Item C:\\ -Recurse", sha: new string('a', 64)), CancellationToken.None);
        Assert.Null(r.Outcome);
        Assert.StartsWith("sha256_mismatch", r.Error);
        Assert.Empty(runner.Calls);
        var bad = await pair.Server.RunUserStepAsync(Step("x", paramsJson: "[1]"), CancellationToken.None);
        Assert.StartsWith("bad_params", bad.Error);
    }

    [Fact]
    public async Task A_user_step_timeout_and_huge_output_are_reported_and_fit_one_frame()
    {
        var runner = new FakeProcessRunner
        {
            Handler = (_, _) => Task.FromResult(new ProcessOutcome { TimedOut = true, Stdout = new string('\u0001', 200_000) + "x", Stderr = new string('é', 250_000), Duration = TimeSpan.FromSeconds(60) }),
        };
        await using var pair = await HelperPair.StartAsync(Alex, runner: runner);
        var r = await pair.Server.RunUserStepAsync(Step("x"), CancellationToken.None);
        Assert.Null(r.Error);
        Assert.True(r.Outcome!.TimedOut);
        Assert.Null(r.Outcome.ExitCode);
        Assert.EndsWith("x", r.Outcome.Stdout);                        // the end (where the result line would be) survives
        Assert.True(r.Outcome.StdoutTruncated || r.Outcome.StderrTruncated);
    }

    [Fact]
    public async Task A_running_user_step_is_answered_with_session_ended_when_windows_ends_the_session()
    {
        var release = new TaskCompletionSource<ProcessOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeProcessRunner { Handler = (_, _) => release.Task };
        await using var pair = await HelperPair.StartAsync(Alex, runner: runner);
        var running = pair.Server.RunUserStepAsync(Step("Start-Sleep 600"), CancellationToken.None);
        for (var i = 0; i < 100 && runner.Calls.Count == 0; i++) await Task.Delay(50);
        Assert.Single(runner.Calls);

        var answered = await pair.Helper!.Connection.SessionEndingAsync("Windows is restarting or shutting down", TimeSpan.FromSeconds(5));
        Assert.Equal(1, answered);
        var r = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(r.Outcome);
        Assert.StartsWith("session_ended: Windows is restarting or shutting down", r.Error);
        Assert.Contains("was stopped before it finished", r.Error);

        // The script's own end comes later: it is not sent (a second answer would close the pipe), the helper stays attached.
        release.SetResult(FakeProcessRunner.Exit(0, FakeProcessRunner.Result("""{"ok":true}"""), ""));
        await Task.Delay(300);
        Assert.True(pair.Server.IsAttached);

        // A step asked for after that is refused the same way and never runs.
        var late = await pair.Server.RunUserStepAsync(Step("Get-Date"), CancellationToken.None);
        Assert.StartsWith("session_ended:", late.Error);
        Assert.Contains("did not start", late.Error);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task Session_ending_with_no_step_running_sends_nothing()
    {
        await using var pair = await HelperPair.StartAsync(Alex);
        Assert.Equal(0, await pair.Helper!.Connection.SessionEndingAsync("OFFICE\\alex is signing out of Windows", TimeSpan.FromSeconds(5)));
        Assert.Equal(0, await pair.Helper.Connection.SessionEndingAsync("again", TimeSpan.FromSeconds(5)));
        await Task.Delay(200);
        Assert.True(pair.Server.IsAttached);
    }

    // ---- staff links ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_staff_link_comes_from_the_server_for_the_sessions_own_user()
    {
        using var t = await ToolRig.CreateAsync();
        var server = t.Server.BaseAddress.ToString();
        await using var pair = await HelperPair.StartAsync(Alex, staffToken: t.Rig.Parts.StaffTokens.AnswerAsync, hello: TestSessions.Hello(server));
        var url = await pair.Helper!.Connection.RequestStaffTokenAsync("install", CancellationToken.None);
        Assert.Equal($"{server}install?token=t-install-2", url.AbsoluteUri);
        var asked = Assert.Single(t.Server.StaffTokenRequests);
        Assert.Equal(Alex.Sid, (string?)asked["sid"]);
        Assert.Equal(Alex.Username, (string?)asked["username"]);
        Assert.Equal("Test User 2", (string?)asked["display_name"]);
        Assert.Equal(2, (int)asked["session_id"]!);
        Assert.Equal("install", (string?)asked["page"]);

        // Asked again at once: refused on the agent, the server is not called.
        var again = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper.Connection.RequestStaffTokenAsync("help", CancellationToken.None));
        Assert.Contains("wait a moment", again.Message);
        Assert.Single(t.Server.StaffTokenRequests);
    }

    [Fact]
    public async Task A_staff_link_to_another_site_or_a_refusal_is_not_opened()
    {
        using var t = await ToolRig.CreateAsync();
        var server = t.Server.BaseAddress.ToString();
        var noGap = new HelperPipeOptions { ConnectTimeout = TimeSpan.FromSeconds(10), AttachTimeout = TimeSpan.FromSeconds(5), StaffTokenMinGap = TimeSpan.Zero };
        await using var pair = await HelperPair.StartAsync(Alex, staffToken: t.Rig.Parts.StaffTokens.AnswerAsync, hello: TestSessions.Hello(server), options: noGap);
        t.Server.StaffTokenAnswer = _ => new FakeResponse(200, new JsonObject { ["url"] = "https://evil.example/help?token=x" });
        var foreign = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper!.Connection.RequestStaffTokenAsync("help", CancellationToken.None));
        Assert.Contains("cannot be opened", foreign.Message);
        t.Server.StaffTokenAnswer = _ => new FakeResponse(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found" } });
        var missing = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper!.Connection.RequestStaffTokenAsync("device", CancellationToken.None));
        Assert.Contains("not available", missing.Message);
        t.Server.StaffTokenAnswer = _ => new FakeResponse(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited" } });
        var limited = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper!.Connection.RequestStaffTokenAsync("help", CancellationToken.None));
        Assert.Contains("wait a minute", limited.Message);
    }

    // ---- ITCC Support (10 Dec 2026) -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Support_is_switched_for_the_sessions_own_user_and_every_window_follows_the_server()
    {
        using var t = await ToolRig.CreateAsync();
        var hello = TestSessions.Hello(t.Server.BaseAddress.ToString());
        var noGap = new HelperPipeOptions { ConnectTimeout = TimeSpan.FromSeconds(10), AttachTimeout = TimeSpan.FromSeconds(5), StaffTokenMinGap = TimeSpan.Zero };
        await using var mine = await HelperPair.StartAsync(Alex, hello: hello, options: noGap, support: t.Rig.Parts.Support.AnswerAsync);
        await using var other = await HelperPair.StartAsync(TestSessions.Remote(), hello: hello, options: noGap, support: t.Rig.Parts.Support.AnswerAsync);
        t.Rig.Parts.Helpers.Register(mine.Server);
        t.Rig.Parts.Helpers.Register(other.Server);
        var seen = new List<HelperMessage>();
        other.Helper!.Connection.SupportChanged += m => { lock (seen) seen.Add(m); };

        var status = await mine.Helper!.Connection.RequestSupportAsync(SupportActions.Status, null, null, CancellationToken.None);
        Assert.False(status.On);
        Assert.True(status.Required);

        var on = await mine.Helper.Connection.RequestSupportAsync(SupportActions.On, 120, "  Outlook will not open\u0007 ", CancellationToken.None);
        Assert.True(on.On);
        Assert.Equal("2026-12-10T12:00:00Z", on.Until);
        var asked = t.Server.SupportRequests[^1];
        Assert.Equal("on", (string?)asked["action"]);
        Assert.Equal(Alex.Sid, (string?)asked["sid"]);                       // what Windows reported, not what the helper says
        Assert.Equal(Alex.Username, (string?)asked["username"]);
        Assert.Equal(2, (int)asked["session_id"]!);
        Assert.Equal(120, (int)asked["minutes"]!);
        Assert.Equal("Outlook will not open", (string?)asked["note"]);           // trimmed, control characters dropped
        Assert.Equal(on.On, mine.Helper.Connection.LastSupport?.On);
        // The other session's window was told without asking.
        await WaitUntil(() => { lock (seen) return seen.Any(m => m.On == true && m.Id is null); });

        // A technician ends it on the server: the next heartbeat tells every window.
        t.Server.SupportOn = false;
        t.Server.SupportInHeartbeat = true;
        await t.Rig.Parts.Heartbeat.BeatOnceAsync(CancellationToken.None);
        await WaitUntil(() => mine.Helper.Connection.LastSupport?.On == false && other.Helper.Connection.LastSupport?.On == false);
        var pushes = t.Server.SupportRequests.Count;
        await t.Rig.Parts.Heartbeat.BeatOnceAsync(CancellationToken.None);   // the same state again: no push, no request
        Assert.Equal(pushes, t.Server.SupportRequests.Count);

        // The server refuses or cannot be reached: plain words, the switch as it was.
        t.Server.SupportAnswer = _ => new FakeResponse(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited" } });
        var limited = await Assert.ThrowsAsync<HelperRequestException>(() => mine.Helper.Connection.RequestSupportAsync(SupportActions.On, 60, null, CancellationToken.None));
        Assert.Contains("wait a minute", limited.Message);
        t.Server.SupportAnswer = _ => new FakeResponse(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found" } });
        var missing = await Assert.ThrowsAsync<HelperRequestException>(() => mine.Helper.Connection.RequestSupportAsync(SupportActions.Off, null, null, CancellationToken.None));
        Assert.Contains("not available", missing.Message);
    }

    // ---- Mikroserv cloud (10 Dec 2026) --------------------------------------------------------------------------------------

    [Fact]
    public async Task Cloud_status_and_join_go_through_the_agent()
    {
        using var t = await ToolRig.CreateAsync();
        var hello = new HelperHelloContext(new Uri(t.Server.BaseAddress.ToString()).GetLeftPart(UriPartial.Authority), 7, "0.6.0");
        var noGap = new HelperPipeOptions { ConnectTimeout = TimeSpan.FromSeconds(10), AttachTimeout = TimeSpan.FromSeconds(5), StaffTokenMinGap = TimeSpan.Zero };
        var join = new CloudJoin(t.Rig.Parts.Api, t.Rig.Parts.Settings, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await using var pair = await HelperPair.StartAsync(Alex, hello: hello, options: noGap, cloud: join.AnswerAsync);
        var c = pair.Helper!.Connection;
        Assert.True(c.AgentKnowsCloud);
        t.Rig.Parts.Settings.Update(s => { s.DeviceStatus = "pending"; s.CloudRequested = false; });
        var status = await c.RequestCloudAsync(CloudActions.Status, null, null, null, CancellationToken.None);
        Assert.Equal("pending", status.DeviceStatus); Assert.False(status.Cloud);
        Assert.Empty(t.Server.CloudRequests);

        var joined = await c.RequestCloudAsync(CloudActions.Join, " Ayesha\r\n", "082 000 0000", "Printer\u0007 broken", CancellationToken.None);
        Assert.True(joined.Cloud);
        Assert.True(t.Rig.Parts.Settings.Snapshot().CloudRequested);
        var sent = t.Server.CloudRequests[^1];
        Assert.Equal("Ayesha", (string?)sent["person"]);
        Assert.Equal("Printer broken", (string?)sent["note"]);

        t.Server.CloudAnswer = _ => new FakeResponse(429, new JsonObject { ["error"] = new JsonObject { ["code"] = "rate_limited" } });
        var limited = await Assert.ThrowsAsync<HelperRequestException>(() => c.RequestCloudAsync(CloudActions.Join, "A", "B", null, CancellationToken.None));
        Assert.Contains("wait an hour", limited.Message);
        Assert.True(pair.Server.IsAttached);
    }

    [Fact]
    public async Task An_older_agent_is_never_sent_cloud_request()
    {
        await using var pair = await HelperPair.StartAsync(Alex);                // hello says 0.5.0-test
        Assert.False(pair.Helper!.Connection.AgentKnowsCloud);
        var e = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper.Connection.RequestCloudAsync(CloudActions.Status, null, null, null, CancellationToken.None));
        Assert.Contains("newer", e.Message);
        Assert.True(pair.Server.IsAttached);
    }

    [Fact]
    public async Task Support_without_a_handler_says_it_is_not_available()
    {
        await using var pair = await HelperPair.StartAsync(Alex);
        var e = await Assert.ThrowsAsync<HelperRequestException>(() => pair.Helper!.Connection.RequestSupportAsync(SupportActions.Status, null, null, CancellationToken.None));
        Assert.Contains("not available", e.Message);
        Assert.True(pair.Server.IsAttached);                                   // an error answer is not a protocol fault
    }

    private static async Task WaitUntil(Func<bool> ok)
    {
        for (var i = 0; i < 100 && !ok(); i++) await Task.Delay(50);
        Assert.True(ok());
    }

    [Fact]
    public void The_helper_opens_only_links_on_the_agents_server()
    {
        var server = new Uri("https://itcc.vcom.co.za");
        Assert.True(HelperConnection.SameServer(new Uri("https://itcc.vcom.co.za/help?token=abc"), server));
        Assert.True(HelperConnection.SameServer(new Uri("https://ITCC.vcom.co.za/devices/device.html?token=abc"), server));
        Assert.False(HelperConnection.SameServer(new Uri("http://itcc.vcom.co.za/help"), server));
        Assert.False(HelperConnection.SameServer(new Uri("https://itcc.vcom.co.za.evil.example/help"), server));
        Assert.False(HelperConnection.SameServer(new Uri("https://itcc.vcom.co.za:8443/help"), server));
        Assert.False(HelperConnection.SameServer(new Uri("file:///C:/Windows/System32/cmd.exe"), server));
    }

    [Fact]
    public void A_pipe_name_is_the_session_and_32_random_hex_characters()
    {
        var a = HelperPipeServer.NewPipeName(4);
        Assert.Matches("^itcc-4-[0-9a-f]{32}$", a);
        Assert.NotEqual(a, HelperPipeServer.NewPipeName(4));
    }
}
