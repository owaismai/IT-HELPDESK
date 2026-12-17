// The session monitor: its decisions as a pure function (sessions appear and disappear, users change, helpers fail to
// attach, restart backoff at most once a minute), target selection (target_sid / console), and the monitor end to end
// with fake sessions whose "helpers" connect over real pipes: started, attached, found by the hub, events posted,
// stopped when the session ends.
using Itcc.Agent.Runtime;
using Itcc.Agent.Sessions;

namespace Itcc.Agent.Tests;

public class SessionMonitorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero);
    private static readonly UserSession Alex = TestSessions.Console();
    private static readonly UserSession Sam = TestSessions.Remote();

    private static HelperSlotState Slot(UserSession s, bool running = true, bool attached = true, DateTimeOffset? started = null, DateTimeOffset? next = null) =>
        new(s.SessionId, s.Sid, running, attached, started ?? T0, next);

    [Fact]
    public void Every_active_signed_in_session_gets_a_helper()
    {
        var disconnected = new UserSession(4, "Disconnected", @"GOLDNET\amina", "S-1-5-21-1000-2000-3000-1003", false);
        var noSid = new UserSession(5, "Active", @"GOLDNET\ghost", null, false);
        var actions = SessionPlanner.Plan([Alex, Sam, disconnected, noSid], [], T0);
        Assert.Equal([(SessionActionKind.Start, 2), (SessionActionKind.Start, 3)], actions.Select(a => (a.Kind, a.SessionId)));
        // A running, attached helper is left alone; so is one in a session that is now disconnected.
        Assert.Empty(SessionPlanner.Plan([Alex, disconnected], [Slot(Alex), Slot(disconnected)], T0.AddMinutes(5)));
    }

    [Fact]
    public void Helpers_of_ended_sessions_or_other_users_are_stopped()
    {
        var actions = SessionPlanner.Plan([Sam], [Slot(Alex)], T0);
        var stop = Assert.Single(actions, a => a.SessionId == 2);
        Assert.Equal(SessionActionKind.Stop, stop.Kind);
        Assert.True(stop.Remove);
        Assert.Contains(actions, a => a is { Kind: SessionActionKind.Start, SessionId: 3 });

        var otherUser = Alex with { Sid = "S-1-5-21-1000-2000-3000-1009", Username = @"GOLDNET\bilal" };
        var swap = SessionPlanner.Plan([otherUser], [Slot(Alex)], T0);
        Assert.Equal([(SessionActionKind.Stop, 2, true)], swap.Select(a => (a.Kind, a.SessionId, a.Remove)));
    }

    [Fact]
    public void A_helper_that_never_attaches_is_stopped_and_restarted_with_backoff()
    {
        Assert.Empty(SessionPlanner.Plan([Alex], [Slot(Alex, attached: false)], T0.AddSeconds(30)));
        var late = SessionPlanner.Plan([Alex], [Slot(Alex, attached: false)], T0.AddSeconds(61));
        Assert.Equal([(SessionActionKind.Stop, false)], late.Select(a => (a.Kind, a.Remove)));
        // Ended: started again only once NextStartAt has passed.
        Assert.Empty(SessionPlanner.Plan([Alex], [Slot(Alex, running: false, next: T0.AddMinutes(2))], T0.AddMinutes(1)));
        Assert.Equal(SessionActionKind.Start, Assert.Single(SessionPlanner.Plan([Alex], [Slot(Alex, running: false, next: T0.AddMinutes(2))], T0.AddMinutes(2))).Kind);
    }

    [Fact]
    public void Restarts_are_at_most_once_a_minute_and_back_off_after_quick_failures()
    {
        var failures = 0;
        var waits = new List<double>();
        var start = T0;
        for (var i = 0; i < 7; i++)
        {
            var ended = start.AddSeconds(5);                          // dies 5 s after each start
            (failures, var next) = SessionPlanner.AfterExit(start, ended, failures);
            waits.Add((next - ended).TotalSeconds);
            Assert.True(next - start >= TimeSpan.FromMinutes(1));
            start = next;
        }
        Assert.Equal([60, 120, 240, 480, 900, 900, 900], waits);
        // A helper that ran for an hour may start again at once (a minute after its last start has long passed).
        var (reset, again) = SessionPlanner.AfterExit(T0, T0.AddHours(1), 4);
        Assert.Equal(0, reset);
        Assert.True(again <= T0.AddHours(1));
        // One that died after 30 s: its 60 s backoff runs from the exit (T0 + 90 s), never sooner than a minute after its start.
        var (one, soon) = SessionPlanner.AfterExit(T0, T0.AddSeconds(30), 0);
        Assert.Equal(1, one);
        Assert.Equal(T0.AddSeconds(90), soon);
    }

    [Fact]
    public void The_target_is_the_named_user_or_the_console_user()
    {
        var both = new[] { Alex, Sam };
        Assert.Equal(3, HelperHub.PickSession(both, Sam.Sid).Session!.SessionId);
        Assert.Equal(3, HelperHub.PickSession(both, Sam.Sid!.ToLowerInvariant()).Session!.SessionId);
        Assert.Equal(2, HelperHub.PickSession(both, null).Session!.SessionId);
        Assert.Null(HelperHub.PickSession([Sam], null).Session);                       // nobody at the console
        Assert.Null(HelperHub.PickSession(both, "S-1-5-21-9-9-9-9").Session);            // not signed in
        Assert.Equal(2, HelperHub.PickSession(both, "S-1-5-21-9-9-9-9", consoleFallback: true).Session!.SessionId);   // consent: ask the console user
        Assert.Null(HelperHub.PickSession([Alex with { State = "Disconnected" }], null).Session);
        var twice = new[] { Sam with { SessionId = 7 }, Sam with { SessionId = 6, IsConsole = true } };
        Assert.Equal(6, HelperHub.PickSession(twice, Sam.Sid).Session!.SessionId);   // their console session first
    }

    private static (AgentRig Rig, FakeUserSessions Sessions) MonitorRig()
    {
        var sessions = new FakeUserSessions();
        var rig = new AgentRig(sessions: sessions);
        var exe = AgentParts.HelperExe(rig.Paths);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "test stand-in");
        return (rig, sessions);
    }

    [Fact]
    public async Task The_monitor_starts_helpers_the_hub_finds_and_stops_them_when_the_session_ends()
    {
        var (rig, sessions) = MonitorRig();
        using var _ = rig;
        await rig.EnrolActiveAsync();
        sessions.Sessions.Add(Alex);
        var monitor = rig.Parts.Sessions;
        await monitor.TickAsync(CancellationToken.None);
        var started = Assert.Single(sessions.Started);
        await started.Helper.Connection.Attached.WaitAsync(TimeSpan.FromSeconds(10));
        var target = await rig.Parts.Helpers.ResolveAsync(null, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.NotNull(target.Channel);
        Assert.Equal(Alex.Sid, target.Channel!.Identity!.Sid);
        Assert.Equal(rig.Server.BaseAddress.GetLeftPart(UriPartial.Authority), started.Helper.Connection.Hello!.ServerUrl);

        await monitor.TickAsync(CancellationToken.None);                 // nothing changes: no second helper
        Assert.Single(sessions.Started);
        Assert.Contains(rig.Server.Events, e => (string?)e["kind"] == "helper_attached" && (string?)e["data"]!["sid"] == Alex.Sid);

        sessions.Sessions.Clear();                                       // she signs out
        await monitor.TickAsync(CancellationToken.None);
        Assert.True(started.HasExited);                                  // its pipe was closed (and the process killed if still there)
        var none = await rig.Parts.Helpers.ResolveAsync(null, TimeSpan.Zero, CancellationToken.None);
        Assert.True(none.NoUser);
        await monitor.TickAsync(CancellationToken.None);
        Assert.Contains(rig.Server.Events, e => (string?)e["kind"] == "helper_detached");
        Assert.All(rig.Server.Events, e => Assert.Matches("^\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ$", (string)e["at"]!));
    }

    [Fact]
    public async Task A_helper_that_cannot_start_waits_for_its_backoff()
    {
        var (rig, sessions) = MonitorRig();
        using var _ = rig;
        await rig.EnrolActiveAsync();
        sessions.Sessions.Add(Alex);
        sessions.FailStart = true;
        await rig.Parts.Sessions.TickAsync(CancellationToken.None);
        sessions.FailStart = false;
        await rig.Parts.Sessions.TickAsync(CancellationToken.None);       // within the minute: not tried again
        Assert.Empty(sessions.Started);
        var target = await rig.Parts.Helpers.ResolveAsync(null, TimeSpan.FromMilliseconds(300), CancellationToken.None);
        Assert.Null(target.Channel);
        Assert.False(target.NoUser);
        Assert.Contains("not running", target.Reason);
    }

    [Fact]
    public async Task No_helper_is_started_before_enrolment_or_when_the_exe_is_missing()
    {
        var sessions = new FakeUserSessions();
        using var rig = new AgentRig(sessions: sessions);
        sessions.Sessions.Add(Alex);
        await rig.Parts.Sessions.TickAsync(CancellationToken.None);       // not enrolled: nothing to tell a helper
        Assert.Empty(sessions.Started);
        await rig.EnrolActiveAsync();
        await rig.Parts.Sessions.TickAsync(CancellationToken.None);       // enrolled, but itcc-helper.exe is not there
        Assert.Empty(sessions.Started);
    }
}
