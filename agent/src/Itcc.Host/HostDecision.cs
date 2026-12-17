// The ITCC Host's whole decision, as one pure function the tests can drive: switch to a pending agent version, keep it
// once it has had an accepted heartbeat, or roll back to the previous version after 5 minutes without one. A pending
// version is switched to once the running agent has ended (sys.agent_update reports its result and then exits with code
// 75), or after a 2-minute grace when it does not end by itself (then it is stopped).
namespace Itcc.Host;

/// <summary>versions/current.json. Trial = a new version that has not yet proved itself with a heartbeat.</summary>
public sealed record CurrentVersion(string Version, string? Previous = null, long? SwitchedAt = null, bool Trial = false);

/// <summary>
/// Everything the decision looks at. Times are unix seconds. ChildRunning = the agent process is still running; PendingAt =
/// when pending.json was written (its modification time).
/// </summary>
public sealed record HostSnapshot(CurrentVersion? Current, string? PendingVersion, bool PendingExeExists, long? HeartbeatAt, long Now,
    bool ChildRunning = false, long? PendingAt = null);

public enum HostAction
{
    /// <summary>Keep (or start) the current version.</summary>
    Run,
    /// <summary>pending.json names a version that is ready: make it current on trial.</summary>
    SwitchToPending,
    /// <summary>pending.json is unusable (missing build, or already current): drop it.</summary>
    RejectPending,
    /// <summary>The version on trial has had an accepted heartbeat: keep it.</summary>
    Commit,
    /// <summary>No accepted heartbeat within the trial window: go back to the previous version.</summary>
    Rollback,
    /// <summary>Nothing is installed yet.</summary>
    Wait,
    /// <summary>A version is ready in pending.json but the agent that wrote it is still reporting its result: let it end by itself.</summary>
    WaitForAgentExit,
}

public static class HostDecision
{
    public static readonly TimeSpan TrialWindow = TimeSpan.FromMinutes(5);
    /// <summary>How long a running agent may take to report a self-update and end by itself before it is stopped.</summary>
    public static readonly TimeSpan ExitGrace = TimeSpan.FromMinutes(2);
    /// <summary>The agent's exit code after a self-update (Itcc.Agent AgentExitCodes.UpdatePending): switch now, no restart delay.</summary>
    public const int UpdateExitCode = 75;

    public static HostAction Decide(HostSnapshot s)
    {
        if (s.PendingVersion is not null)
        {
            if (!s.PendingExeExists || s.PendingVersion == s.Current?.Version) return HostAction.RejectPending;
            var young = s.PendingAt is { } at && s.Now - at < (long)ExitGrace.TotalSeconds;
            return s.ChildRunning && young ? HostAction.WaitForAgentExit : HostAction.SwitchToPending;
        }
        if (s.Current is null) return HostAction.Wait;
        if (!s.Current.Trial || s.Current.SwitchedAt is not { } switchedAt) return HostAction.Run;
        // A heartbeat file written after the switch proves the new version works.
        if (s.HeartbeatAt is { } beat && beat > switchedAt) return HostAction.Commit;
        if (s.Now - switchedAt >= (long)TrialWindow.TotalSeconds)
            return s.Current.Previous is null ? HostAction.Run : HostAction.Rollback;   // nothing to go back to: keep trying
        return HostAction.Run;
    }

    /// <summary>Wait before restarting an agent that exited: 5 s, then 30 s, then 60 s for every further quick exit.</summary>
    public static TimeSpan RestartDelay(int quickExitsInARow) => quickExitsInARow switch
    {
        <= 1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromSeconds(60),
    };
}
