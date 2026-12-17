// The session monitor's decisions as pure functions (tested without Windows): which helpers to start and stop for the
// sessions Windows reports now, and when a helper that ended may be started again. Rules: every Active session with a
// known user SID gets a helper; a helper whose session ended, or whose session now has another user, is stopped; one that
// started but never attached within the attach timeout is stopped; a helper that ended is started again at most once a
// minute, later after quick failures (1, 2, 4, 8, then every 15 minutes); a helper in a disconnected session is left alone
// (it is there when the user comes back), but none is started in one.
namespace Itcc.Agent.Sessions;

/// <summary>What the monitor knows about the helper slot of one session.</summary>
public sealed record HelperSlotState(int SessionId, string? Sid, bool Running, bool Attached, DateTimeOffset StartedAt, DateTimeOffset? NextStartAt);

public enum SessionActionKind { Start, Stop }

/// <summary>Remove = forget the slot (session gone or other user) rather than keep it for the restart backoff.</summary>
public sealed record SessionAction(SessionActionKind Kind, int SessionId, string Reason, bool Remove = false);

public sealed class SessionPlannerSettings
{
    public TimeSpan AttachTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>A helper that ends within this time counts as a failed start.</summary>
    public TimeSpan QuickExit { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan MinRestartGap { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(15);
}

public static class SessionPlanner
{
    public static IReadOnlyList<SessionAction> Plan(IReadOnlyList<UserSession> sessions, IReadOnlyCollection<HelperSlotState> slots, DateTimeOffset now,
        SessionPlannerSettings? settings = null)
    {
        settings ??= new SessionPlannerSettings();
        var actions = new List<SessionAction>();
        var bySession = sessions.GroupBy(s => s.SessionId).ToDictionary(g => g.Key, g => g.First());
        var slotBySession = new Dictionary<int, HelperSlotState>();
        foreach (var slot in slots)
        {
            if (!bySession.TryGetValue(slot.SessionId, out var session))
            {
                actions.Add(new SessionAction(SessionActionKind.Stop, slot.SessionId, "the session ended", Remove: true));
                continue;
            }
            if (slot.Sid is not null && session.Sid is not null && !string.Equals(slot.Sid, session.Sid, StringComparison.OrdinalIgnoreCase))
            {
                actions.Add(new SessionAction(SessionActionKind.Stop, slot.SessionId, "another user is signed in to this session now", Remove: true));
                continue;
            }
            slotBySession[slot.SessionId] = slot;
        }
        foreach (var session in sessions.OrderBy(s => s.SessionId))
        {
            if (!session.IsActive || session.Sid is null) continue;
            if (!slotBySession.TryGetValue(session.SessionId, out var slot))
            {
                if (!actions.Any(a => a.SessionId == session.SessionId)) actions.Add(new SessionAction(SessionActionKind.Start, session.SessionId, "a user is signed in"));
                continue;
            }
            if (slot.Running)
            {
                if (!slot.Attached && now - slot.StartedAt > settings.AttachTimeout)
                    actions.Add(new SessionAction(SessionActionKind.Stop, session.SessionId, $"the helper did not attach within {settings.AttachTimeout.TotalSeconds:0} s"));
                continue;
            }
            if (slot.NextStartAt is null || now >= slot.NextStartAt.Value)
                actions.Add(new SessionAction(SessionActionKind.Start, session.SessionId, "the helper ended; starting it again"));
        }
        return actions;
    }

    /// <summary>After a helper ended: its quick-failure count and the earliest time it may start again (never sooner than a minute after its start).</summary>
    public static (int QuickFailures, DateTimeOffset NextStartAt) AfterExit(DateTimeOffset startedAt, DateTimeOffset endedAt, int quickFailures,
        SessionPlannerSettings? settings = null)
    {
        settings ??= new SessionPlannerSettings();
        if (endedAt - startedAt >= settings.QuickExit) return (0, startedAt + settings.MinRestartGap);
        var failures = quickFailures + 1;
        var backoff = TimeSpan.FromTicks(Math.Min(settings.MaxBackoff.Ticks, settings.MinRestartGap.Ticks << Math.Min(failures - 1, 10)));
        var next = endedAt + backoff;
        var earliest = startedAt + settings.MinRestartGap;
        return (failures, next < earliest ? earliest : next);
    }
}
