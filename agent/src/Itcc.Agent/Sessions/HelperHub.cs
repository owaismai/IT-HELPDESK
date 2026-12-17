// Finds the helper a job's consent or user step goes to (planning/08 11.6: the reporter is the affected user). With a
// target_sid: that user's Active session (the console one if they have several, else the lowest session id); when they
// are not signed in, a consent-only job (run_as system) asks whoever is at the console instead (11.6: "R2 steps ask that
// logged-on user"), but a user step never runs in someone else's session. Without target_sid: the active console session.
// Nobody there = no user (declined_by_user, answer no_user); the user is there but their
// helper is not attached (after waiting a little for one that is starting) = helper unavailable. The session monitor keeps
// the hub's list of sessions and helpers current; tests fill it by hand.
namespace Itcc.Agent.Sessions;

/// <summary>Channel set = ask it. Session null = nobody to ask (Reason). Session set but no Channel = the helper is unavailable (Reason).</summary>
public sealed record HelperTarget(IHelperChannel? Channel, UserSession? Session, string Reason)
{
    public bool NoUser => Session is null;
}

public interface IUserHelpers
{
    /// <param name="consoleFallback">When the target user is not signed in, ask the console user instead (consent only, never user steps).</param>
    Task<HelperTarget> ResolveAsync(string? targetSid, TimeSpan waitForAttach, CancellationToken ct, bool consoleFallback = false);
}

public sealed class HelperHub : IUserHelpers
{
    private readonly object _gate = new();
    private IReadOnlyList<UserSession> _sessions = [];
    private readonly Dictionary<int, IHelperChannel> _helpers = [];

    public static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(200);

    public IReadOnlyList<UserSession> Sessions { get { lock (_gate) return _sessions; } }

    public void UpdateSessions(IReadOnlyList<UserSession> sessions)
    {
        lock (_gate) _sessions = sessions;
    }

    public void Register(IHelperChannel helper)
    {
        lock (_gate) _helpers[helper.Session.SessionId] = helper;
    }

    public void Unregister(IHelperChannel helper)
    {
        lock (_gate)
        {
            if (_helpers.TryGetValue(helper.Session.SessionId, out var current) && ReferenceEquals(current, helper)) _helpers.Remove(helper.Session.SessionId);
        }
    }

    /// <summary>Every registered helper (ITCC Support pushes its state to the attached ones).</summary>
    public IReadOnlyList<IHelperChannel> Helpers()
    {
        lock (_gate) return [.. _helpers.Values];
    }

    public IHelperChannel? HelperOf(int sessionId)
    {
        lock (_gate) return _helpers.GetValueOrDefault(sessionId);
    }

    /// <summary>The session a job goes to, or null and why.</summary>
    public static (UserSession? Session, string Reason) PickSession(IReadOnlyList<UserSession> sessions, string? targetSid, bool consoleFallback = false)
    {
        var active = sessions.Where(s => s.IsActive && s.Sid is not null).ToList();
        var console = active.FirstOrDefault(s => s.IsConsole);
        if (targetSid is { Length: > 0 })
        {
            var theirs = active.Where(s => string.Equals(s.Sid, targetSid, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.IsConsole).ThenBy(s => s.SessionId).FirstOrDefault();
            if (theirs is not null) return (theirs, "target_sid");
            if (consoleFallback && console is not null) return (console, $"{targetSid} is not signed in; asking the user at the console");
            return (null, $"{targetSid} is not signed in to this PC (or their session is not active)");
        }
        return console is null ? (null, "nobody is signed in at this PC's console") : (console, "the active console session");
    }

    public async Task<HelperTarget> ResolveAsync(string? targetSid, TimeSpan waitForAttach, CancellationToken ct, bool consoleFallback = false)
    {
        var deadline = DateTimeOffset.UtcNow + waitForAttach;
        while (true)
        {
            var (session, reason) = PickSession(Sessions, targetSid, consoleFallback);
            if (session is null) return new HelperTarget(null, null, reason);
            var helper = HelperOf(session.SessionId);
            if (helper is { IsAttached: true }) return new HelperTarget(helper, session, reason);
            if (DateTimeOffset.UtcNow >= deadline)
                return new HelperTarget(null, session, $"the ITCC helper in session {session.SessionId} ({session.Username}) is not running or not attached");
            await Task.Delay(PollEvery, ct);
        }
    }
}
