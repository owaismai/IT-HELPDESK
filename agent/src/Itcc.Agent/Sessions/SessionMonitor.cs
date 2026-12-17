// Keeps one itcc-helper.exe running in every Active user session (planning/06 9.1): every 10 s it reads the sessions,
// lets SessionPlanner decide, and starts or stops helpers. Starting = a new pipe \\.\pipe\itcc-<session>-<random> (its
// HelperPipeServer listens first), then the helper as the session's user ("<ProgramFiles>\ITCC\versions\<ver>\itcc-helper.exe"
// run --session N --pipe NAME) and the pipe told which process id to expect. A helper that ends is started again with
// backoff (at most once a minute); helpers of ended sessions are stopped; when the agent stops, its helpers are stopped
// too. Attach and detach are posted as events. The agent owns the helpers; ITCC Host never starts one.
using System.Text.Json.Nodes;
using Itcc.Shared;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

public sealed class SessionMonitorOptions
{
    public TimeSpan Every { get; init; } = TimeSpan.FromSeconds(10);
    public required string HelperExe { get; init; }
    public SessionPlannerSettings Planner { get; init; } = new();
    public HelperPipeOptions Pipe { get; init; } = new();
}

public sealed class SessionMonitor(IUserSessions sessions, HelperHub hub, Func<HelperHelloContext?> hello, StaffTokenHandler staffToken,
    AgentEvents? events, SessionMonitorOptions options, IClock clock, ILoggerFactory loggers)
{
    private sealed class Slot
    {
        public required UserSession Session { get; set; }
        public HelperPipeServer? Server { get; set; }
        public Task? ServerTask { get; set; }
        public IHelperProcess? Process { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public int QuickFailures { get; set; }
        public DateTimeOffset? NextStartAt { get; set; }
        public bool Running => Server is not null;
    }

    private readonly ILogger _logger = loggers.CreateLogger<SessionMonitor>();
    /// <summary>ITCC Support (10 Dec 2026): given to every helper pipe the monitor starts.</summary>
    public SupportHandler? Support { get; set; }
    /// <summary>cloud_request (10 Dec 2026): given to every helper pipe the monitor starts.</summary>
    public SupportHandler? Cloud { get; set; }
    private readonly Dictionary<int, Slot> _slots = [];
    private CancellationToken _stopping;
    private bool _saidUnavailable;
    private DateTimeOffset? _missingExeUntil;

    public async Task RunAsync(CancellationToken ct)
    {
        _stopping = ct;
        if (sessions.Unavailable is { } why) _logger.LogInformation("No ITCC helpers on this machine: {Why}", why);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await TickAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _logger.LogError(e, "Session check failed");
                }
                await Task.Delay(options.Every, ct);
            }
        }
        finally
        {
            await StopAllAsync("the agent is stopping");
        }
    }

    /// <summary>One check: read the sessions, end what ended, then start and stop as the planner says.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        _stopping = ct;
        if (sessions.Unavailable is { } why)
        {
            if (!_saidUnavailable) _logger.LogDebug("Sessions not checked: {Why}", why);
            _saidUnavailable = true;
            hub.UpdateSessions([]);
            return;
        }
        var list = sessions.List();
        hub.UpdateSessions(list);
        var now = clock.UtcNow;
        foreach (var slot in _slots.Values.Where(s => s.Running && (s.ServerTask!.IsCompleted || s.Process is { HasExited: true })).ToList())
            await EndAsync(slot, slot.ServerTask!.IsCompleted ? slot.Server!.DetachReason ?? "the pipe closed" : "the helper process ended", now);

        var states = _slots.Values.Select(s => new HelperSlotState(s.Session.SessionId, s.Session.Sid, s.Running, s.Server?.IsAttached ?? false, s.StartedAt, s.NextStartAt)).ToList();
        foreach (var action in SessionPlanner.Plan(list, states, now, options.Planner))
        {
            var slot = _slots.GetValueOrDefault(action.SessionId);
            if (action.Kind == SessionActionKind.Stop)
            {
                if (slot is null) continue;
                _logger.LogInformation("Stopping the helper of session {Session}: {Reason}", action.SessionId, action.Reason);
                await EndAsync(slot, action.Reason, now);
                if (action.Remove) _slots.Remove(action.SessionId);
            }
            else
            {
                var session = list.First(s => s.SessionId == action.SessionId);
                Start(slot ?? (_slots[session.SessionId] = new Slot { Session = session }), session, action.Reason, now);
            }
        }
        if (events is not null) await events.FlushAsync(ct);
    }

    private void Start(Slot slot, UserSession session, string reason, DateTimeOffset now)
    {
        slot.Session = session;
        if (hello() is not { } context) return;                   // not enrolled yet: nothing to tell a helper
        if (_missingExeUntil is { } until && now < until) return;
        if (!File.Exists(options.HelperExe))
        {
            _logger.LogWarning("The ITCC helper {Exe} is missing; no helper is started (checked again in 10 minutes)", options.HelperExe);
            _missingExeUntil = now + TimeSpan.FromMinutes(10);
            return;
        }
        var pipeName = HelperPipeServer.NewPipeName(session.SessionId);
        var server = new HelperPipeServer(session, pipeName, context, staffToken, clock, loggers.CreateLogger<HelperPipeServer>(), options.Pipe)
        {
            OnAttached = s => events?.Enqueue(AgentEventKinds.HelperAttached, Describe(s)),
            OnDetached = s => events?.Enqueue(AgentEventKinds.HelperDetached, Describe(s, s.DetachReason)),
            Support = Support,
            Cloud = Cloud,
        };
        slot.Server = server;
        slot.ServerTask = Task.Run(() => server.RunAsync(_stopping));
        slot.StartedAt = now;
        try
        {
            slot.Process = sessions.StartHelper(session, options.HelperExe, pipeName);
            server.ExpectClient(slot.Process.Id);
            hub.Register(server);
            _logger.LogInformation("Started the helper in session {Session} for {User} (pid {Pid}): {Reason}", session.SessionId, session.Username, slot.Process.Id, reason);
        }
        catch (HelperLaunchException e)
        {
            _logger.LogWarning("Could not start the helper in session {Session}: {Error}", session.SessionId, e.Message);
            _ = server.DisposeAsync();
            slot.Server = null;
            slot.ServerTask = null;
            (slot.QuickFailures, var next) = SessionPlanner.AfterExit(slot.StartedAt, now, slot.QuickFailures, options.Planner);
            slot.NextStartAt = next;
        }
    }

    private async Task EndAsync(Slot slot, string reason, DateTimeOffset now)
    {
        if (slot.Server is { } server)
        {
            hub.Unregister(server);
            await server.DisposeAsync();
            if (slot.ServerTask is { } task) await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
        }
        if (slot.Process is { } process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        if (slot.Server is not null)
        {
            (slot.QuickFailures, var next) = SessionPlanner.AfterExit(slot.StartedAt, now, slot.QuickFailures, options.Planner);
            slot.NextStartAt = next;
            _logger.LogInformation("Helper of session {Session} ended ({Reason}); next start not before {Next:HH:mm:ss} UTC", slot.Session.SessionId, reason, next);
        }
        slot.Server = null;
        slot.ServerTask = null;
        slot.Process = null;
    }

    private async Task StopAllAsync(string reason)
    {
        foreach (var slot in _slots.Values.ToList()) await EndAsync(slot, reason, clock.UtcNow);
        _slots.Clear();
    }

    private static JsonObject Describe(HelperPipeServer s, string? reason = null)
    {
        var o = new JsonObject { ["session_id"] = s.Session.SessionId, ["username"] = s.Session.Username };
        if (s.Session.Sid is not null) o["sid"] = s.Session.Sid;
        if (s.Identity?.HelperVersion is { } v) o["helper_version"] = v;
        if (reason is not null) o["reason"] = reason.Length > 300 ? reason[..300] : reason;
        return o;
    }
}
