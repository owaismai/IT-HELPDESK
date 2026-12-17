// The agent against the in-process fake server: enrol (202) -> heartbeat while pending -> approved -> wanted inventory
// sections sent -> manifest checked; clock skew fixed with the server's time; replay, 5xx and unreachable retries;
// 410 retired stops; a job for a tool the signed manifest does not list is journaled and answered failed once; crash
// recovery reports interrupted. (Running tools end to end: ToolRunnerTests.)
using System.Text.Json.Nodes;
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Agent.Keys;
using Itcc.Agent.Runtime;
using Itcc.Agent.Sessions;
using Itcc.Agent.Tools;
using Itcc.Agent.Tools.Verification;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Journal;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public sealed class AgentRig : IDisposable
{
    public TempDir Dir { get; } = new();
    public FakeItccServer Server { get; } = new();
    public RecordingDelay Delay { get; } = new();
    public AgentPaths Paths { get; }
    public PlainFileKeyStore Keys { get; }
    public AgentParts Parts { get; }
    /// <summary>The options the parts were made with (a test may set RequestExit afterwards: the runner reads it when it is needed).</summary>
    public AgentPartsOptions Options { get; }

    public AgentRig(IClock? clock = null, string? serverUrl = null, int maxAttempts = 5, IProcessRunner? processRunner = null, IVerificationProbes? probes = null,
        ToolRunnerSettings? runnerSettings = null, IUserSessions? sessions = null, Itcc.Agent.Updates.IUpdateAgent? updates = null,
        IProcessRunner? pwsh7Runner = null)
    {
        Paths = new AgentPaths(Dir.Combine("data"), Dir.Combine("program"));
        Paths.EnsureDataFolders();
        var settings = new SettingsStore(Paths.SettingsFile);
        settings.Update(s => { s.ServerUrl = serverUrl ?? Server.BaseAddress.ToString(); s.Env = "dev"; });
        Keys = new PlainFileKeyStore(Paths.Keys, NullLogger.Instance);
        Options = new AgentPartsOptions
        {
            Collectors = FakeCollectors.ForTests(),
            Status = new FixedStatusProvider(new HeartbeatStatus { UptimeS = 100, AgentVersion = "0.3.0", RebootPending = false }),
            Retry = new RetryOptions { Delay = Delay.Delay, MaxAttempts = maxAttempts },
            Delay = Delay.Delay,
            Keys = Keys,
            Clock = clock,
            ProcessRunner = processRunner ?? new FakeProcessRunner(),
            // Never the machine's own PowerShell 7 in a unit test: a pwsh7 tool needs a runner the test gives (ToolRig.Pwsh7).
            Pwsh7Runner = pwsh7Runner ?? new FakeProcessRunner { Unavailable = "no PowerShell 7 runner in this test" },
            Probes = probes ?? new FakeProbes(),
            RunnerSettings = runnerSettings,
            // Never the host's own: no real user sessions, Windows Update Agent or hotfix list in a unit test, on Windows too
            // (CI run 38053405061: the real WUA was picked on windows-latest where the test meant "no WUA").
            Sessions = sessions ?? new NoUserSessions(),
            Updates = updates,
            NoUpdateAgent = updates is null,
            Hotfixes = () => NotMeasured.Because("hotfixes are not read in tests"),
        };
        Parts = AgentParts.Create(Paths, settings, NullLoggerFactory.Instance, Options);
    }

    public async Task<EnrolOutcome> EnrolAsync(string code = "abcd-efgh") =>
        await new Enrolment(Parts.Api, Parts.Settings, Keys, new FakeIdentity(), NullLogger.Instance)
            .RunAsync(code, null, CancellationToken.None, new RetryOptions { Delay = Delay.Delay, MaxAttempts = 2 });

    public async Task<long> EnrolActiveAsync()
    {
        var o = await EnrolAsync();
        Server.Devices[o.DeviceId].Status = DeviceStatuses.Active;
        return o.DeviceId;
    }

    public void Dispose()
    {
        Parts.Dispose();
        Server.Dispose();
        Dir.Dispose();
    }
}

public class AgentFlowTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task Enrol_pending_approve_inventory_manifest()
    {
        using var rig = new AgentRig();
        rig.Server.ManifestVersion = 1;
        var enrolled = await rig.EnrolAsync();
        Assert.Equal(1, enrolled.DeviceId);
        Assert.Equal("pending", enrolled.Status);
        Assert.True(enrolled.SigningKeyPinned);
        var s = rig.Parts.Settings.Snapshot();
        Assert.Equal(1, s.DeviceId);
        Assert.Equal("software", s.KeyType);
        Assert.Equal(rig.Server.KeyId, s.SigningKeyId);
        var enrolBody = rig.Server.RequestsTo("/agent/v1/enrol").Single().Json!;
        Assert.Equal("PC-TEST-01", (string)enrolBody["hostname"]!);
        Assert.Equal("software", (string)enrolBody["key_type"]!);
        Assert.Equal("Test Windows 11 Pro", (string)enrolBody["os"]!["edition"]!);
        Assert.Equal(rig.Keys.PublicKeyPem(), (string)enrolBody["pubkey_pem"]!);

        // Pending: the heartbeat is accepted, nothing is asked for.
        var first = await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Equal("pending", first.DeviceStatus);
        Assert.Empty(first.WantSections);
        Assert.Empty(rig.Server.RequestsTo("/agent/v1/inventory"));
        Assert.NotNull(rig.Parts.State.ReadLastOkHeartbeat());
        var hb = rig.Server.RequestsTo("/agent/v1/heartbeat").Single().Json!;
        Assert.Equal(100, (long)hb["status"]!["uptime_s"]!);
        Assert.False(hb["status"]!.AsObject().ContainsKey("battery"));        // not measured -> left out, never null
        Assert.Equal(10, hb["inventory_hashes"]!.AsObject().Count);

        // A technician approves: every section is wanted and sent, the manifest is fetched and checked.
        rig.Server.Devices[1].Status = DeviceStatuses.Active;
        var second = await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Equal("active", second.DeviceStatus);
        Assert.Equal(InventorySections.All, second.WantSections);
        Assert.Equal(10, rig.Server.RequestsTo("/agent/v1/inventory").Count());
        Assert.Equal("test", (string)rig.Server.InventoryData[(1, "os")]["source"]!);
        Assert.True(File.Exists(rig.Paths.ManifestFile));
        Assert.Equal(1, rig.Parts.Settings.Snapshot().ManifestVersion);
        Assert.Equal("active", rig.Parts.Settings.Snapshot().DeviceStatus);

        // Nothing changed: nothing wanted, no second manifest fetch.
        var third = await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Empty(third.WantSections);
        Assert.Equal(10, rig.Server.RequestsTo("/agent/v1/inventory").Count());
        Assert.Single(rig.Server.RequestsTo("/agent/v1/manifest"));
        Assert.Empty(rig.Server.Problems);
    }

    [Fact]
    public async Task Refused_code_is_reported_plainly()
    {
        using var rig = new AgentRig();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.EnrolAsync("WXYZ-2345"));
        Assert.Contains("refused the enrolment code", e.Message);
        Assert.False(rig.Parts.Settings.Snapshot().IsEnrolled);
    }

    [Fact]
    public async Task Clock_skew_is_fixed_with_the_servers_time()
    {
        var slow = new ManualClock(DateTimeOffset.UtcNow.AddHours(-1));
        using var rig = new AgentRig(slow);
        await rig.EnrolActiveAsync();
        var answer = await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Equal("active", answer.DeviceStatus);
        Assert.NotEmpty(rig.Server.RequestsTo("/agent/v1/time"));
        Assert.InRange(rig.Parts.Clock.Offset.TotalSeconds, 3590, 3610);
        Assert.Equal(2, rig.Server.RequestsTo("/agent/v1/heartbeat").Count());   // refused once, then accepted
    }

    [Fact]
    public async Task Replayed_nonce_is_retried_with_a_new_one()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        var refused = 0;
        rig.Server.Override = r => r.Path == "/agent/v1/heartbeat" && refused++ == 0
            ? new FakeResponse(401, new JsonObject { ["error"] = new JsonObject { ["code"] = "replay", ["message"] = "seen" } })
            : null;
        await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        var nonces = rig.Server.RequestsTo("/agent/v1/heartbeat").Select(r => DevsigCheck.ParseHeader(r.DeviceHeader)!.Nonce).ToList();
        Assert.Equal(2, nonces.Count);
        Assert.NotEqual(nonces[0], nonces[1]);
    }

    [Fact]
    public async Task Server_errors_are_retried_with_backoff()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        rig.Delay.Waits.Clear();
        var failures = 0;
        rig.Server.Override = r => r.Path == "/agent/v1/heartbeat" && failures++ < 2 ? new FakeResponse(503) : null;
        await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Equal(3, rig.Server.RequestsTo("/agent/v1/heartbeat").Count());
        Assert.Equal(2, rig.Delay.Waits.Count);
        Assert.InRange(rig.Delay.Waits[0].TotalSeconds, 1, 2);
        Assert.InRange(rig.Delay.Waits[1].TotalSeconds, 2, 4);
    }

    [Fact]
    public async Task Unreachable_server_gives_up_after_the_allowed_tries()
    {
        var port = new FakeItccServer().Also(s => s.Dispose()).BaseAddress.Port;    // a port nobody listens on now
        using var rig = new AgentRig(serverUrl: $"http://127.0.0.1:{port}/", maxAttempts: 3);
        rig.Parts.Settings.Update(s => { s.DeviceId = 5; s.KeyType = "software"; });
        await Assert.ThrowsAsync<ServerUnavailableException>(() => rig.Parts.Heartbeat.BeatOnceAsync(Ct));
        Assert.Equal(2, rig.Delay.Waits.Count);
    }

    [Fact]
    public async Task Retired_device_stops()
    {
        using var rig = new AgentRig();
        var id = await rig.EnrolActiveAsync();
        rig.Server.Devices[id].Status = DeviceStatuses.Retired;
        await Assert.ThrowsAsync<DeviceRetiredException>(() => rig.Parts.Heartbeat.BeatOnceAsync(Ct));
        await Assert.ThrowsAsync<DeviceRetiredException>(() => rig.Parts.Heartbeat.RunAsync(Ct));
        Assert.Equal(2, rig.Server.RequestsTo("/agent/v1/heartbeat").Count());   // no retry after 410
    }

    [Fact]
    public async Task Unknown_device_is_an_error_not_a_retry_loop()
    {
        using var rig = new AgentRig();
        var id = await rig.EnrolActiveAsync();
        rig.Server.Devices.TryRemove(id, out _);
        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Parts.Heartbeat.BeatOnceAsync(Ct));
        Assert.Equal("unknown_device", e.Code);
    }

    [Fact]
    public async Task Job_for_a_tool_not_in_the_manifest_is_journaled_and_answered_failed_once()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        rig.Server.OfferedJob = new JsonObject { ["id"] = 7, ["tool_name"] = "fix.spooler_reset", ["tool_version"] = 2, ["params"] = new JsonObject(), ["run_as"] = "system", ["attempt"] = 1 };
        var offer = await rig.Parts.Poller.PollOnceAsync(Ct);
        Assert.Equal("7", offer!.Id);
        Assert.Contains("wait=25", rig.Server.RequestsTo("/agent/v1/jobs/next").Single().Query);
        var entry = rig.Parts.Journal.Get("7")!;
        Assert.Equal(JournalStates.Finished, entry.State);
        Assert.True(entry.Reported);
        Assert.Null(entry.StartedAt);                                            // nothing was run
        var (jobId, body) = Assert.Single(rig.Server.Results);
        Assert.Equal("7", jobId);
        Assert.Equal("failed", (string)body["status"]!);
        Assert.StartsWith("tool_not_in_manifest:", (string)body["error"]!);
        Assert.Equal(1, (int)body["attempt"]!);
        Assert.Single(rig.Server.RequestsTo("/agent/v1/manifest"));             // fetched once more, still not there

        await rig.Parts.Poller.PollOnceAsync(Ct);                                  // the same job offered again
        Assert.Single(rig.Server.Results);

        rig.Server.OfferedJob = null;
        Assert.Null(await rig.Parts.Poller.PollOnceAsync(Ct));
    }

    [Fact]
    public async Task Result_kept_until_the_server_has_a_result_route()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        rig.Server.ResultRouteExists = false;
        rig.Server.OfferedJob = new JsonObject { ["id"] = 8, ["tool_name"] = "x", ["attempt"] = 1 };
        await rig.Parts.Poller.PollOnceAsync(Ct);
        var entry = rig.Parts.Journal.Get("8")!;
        Assert.False(entry.Reported);
        Assert.Contains("no result route", entry.LastReportError);
        rig.Server.ResultRouteExists = true;
        Assert.Equal(1, await rig.Parts.Poller.FlushAsync(Ct));
        Assert.True(rig.Parts.Journal.Get("8")!.Reported);
    }

    [Fact]
    public async Task Result_the_server_could_not_be_reached_for_goes_out_at_the_next_answered_poll()
    {
        // ITCC e2e E2E-9: the server stopped while a job ran. The result must not wait for the 5-minute resend (by then the job's
        // lease may have run out and the server would refuse it and run the job again): it goes as soon as the server answers.
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        rig.Server.Override = req => req.Path.EndsWith("/result", StringComparison.Ordinal) ? new FakeResponse(503) : null;
        rig.Server.OfferedJob = new JsonObject { ["id"] = 9, ["tool_name"] = "x", ["attempt"] = 1 };
        await rig.Parts.Poller.PollOnceAsync(Ct);
        Assert.False(rig.Parts.Journal.Get("9")!.Reported);
        Assert.True(rig.Parts.Runner.Reporter.ServerWasUnreachable);
        Assert.Empty(rig.Server.Results);

        rig.Server.Override = null;
        rig.Server.OfferedJob = null;
        Assert.Null(await rig.Parts.Poller.PollOnceAsync(Ct));                    // the server answers the poll (no work) ...
        Assert.True(rig.Parts.Journal.Get("9")!.Reported);                        // ... and the kept result went out with it
        Assert.Equal("9", Assert.Single(rig.Server.Results).JobId);
        Assert.False(rig.Parts.Runner.Reporter.ServerWasUnreachable);
    }

    [Fact]
    public async Task Result_the_server_refused_is_not_sent_again_at_every_poll()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        rig.Server.ResultRouteExists = false;                                     // the server answers, but takes no result
        rig.Server.OfferedJob = new JsonObject { ["id"] = 10, ["tool_name"] = "x", ["attempt"] = 1 };
        await rig.Parts.Poller.PollOnceAsync(Ct);
        Assert.False(rig.Parts.Runner.Reporter.ServerWasUnreachable);
        var sent = rig.Server.RequestsTo("/agent/v1/jobs/10/result").Count();
        rig.Server.OfferedJob = null;
        await rig.Parts.Poller.PollOnceAsync(Ct);
        Assert.Equal(sent, rig.Server.RequestsTo("/agent/v1/jobs/10/result").Count());   // kept for the 5-minute resend only
        Assert.False(rig.Parts.Journal.Get("10")!.Reported);
    }

    [Fact]
    public async Task Jobs_cut_off_by_a_crash_are_reported_interrupted()
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        var before = new JsonFileJournal(rig.Paths.Journal);
        before.Lease("55", 2, "app.install");
        before.MarkStarted("55");
        var recovered = await rig.Parts.Poller.RecoverAsync(Ct);
        Assert.Equal("55", Assert.Single(recovered).JobId);
        var (jobId, body) = Assert.Single(rig.Server.Results);
        Assert.Equal("55", jobId);
        Assert.Equal("interrupted", (string)body["status"]!);
        Assert.Equal(2, (int)body["attempt"]!);
        Assert.NotNull(body["started_at"]);
    }

    [Fact]
    public async Task Manifest_with_another_algorithm_is_refused()
    {
        using var rig = new AgentRig();
        rig.Server.ManifestVersion = 4;
        rig.Server.ManifestAlg = "ed25519";
        await rig.EnrolActiveAsync();
        await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.False(File.Exists(rig.Paths.ManifestFile));
        Assert.Null(rig.Parts.Settings.Snapshot().ManifestVersion);
        Assert.Contains("algorithm", rig.Parts.Manifest.LastError);
        // Not fetched again on every heartbeat (waits RetryAfterFailure).
        await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Single(rig.Server.RequestsTo("/agent/v1/manifest"));
    }

    [Fact]
    public async Task Signing_key_is_pinned_later_when_the_server_had_none_at_enrolment()
    {
        using var rig = new AgentRig();
        rig.Server.Override = r => r.Path == "/agent/v1/signing-key" ? new FakeResponse(404, new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found" } }) : null;
        var o = await rig.EnrolAsync();
        Assert.False(o.SigningKeyPinned);
        rig.Server.Override = null;
        rig.Server.Devices[o.DeviceId].Status = DeviceStatuses.Active;
        rig.Server.ManifestVersion = 2;
        await rig.Parts.Heartbeat.BeatOnceAsync(Ct);
        Assert.Equal(rig.Server.KeyId, rig.Parts.Settings.Snapshot().SigningKeyId);
        Assert.Equal(2, rig.Parts.Settings.Snapshot().ManifestVersion);
    }

    [Fact]
    public async Task Signing_key_whose_id_does_not_match_is_not_pinned()
    {
        using var rig = new AgentRig();
        rig.Server.Override = r => r.Path == "/agent/v1/signing-key"
            ? new FakeResponse(200, new JsonObject { ["key_id"] = "0123456789abcdef", ["public_key_pem"] = rig.Server.SigningKeyPem, ["alg"] = "ES256" })
            : null;
        var o = await rig.EnrolAsync();
        Assert.False(o.SigningKeyPinned);
        Assert.Null(rig.Parts.Settings.Snapshot().SigningKeyId);
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
