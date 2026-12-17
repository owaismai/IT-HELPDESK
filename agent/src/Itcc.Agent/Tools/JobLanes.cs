// Job lanes (16 Dec 2026, the owner: "everything runs in parallel unless it really has to wait"): the agent runs a few jobs at
// once (ToolRunnerSettings.MaxParallelJobs, sent to the server as jobs/next?slots=N), and a job's lanes say what it must not run beside:
//   exclusive  runs alone (it reboots the PC, signs the user out or ends the agent): it waits for every running job, and while it
//              waits or runs no other job starts.
//   install    one installer at a time (msiexec / Click-to-Run / Windows Update / winget / drivers): a second one fails 1618 or worse.
//   desktop    run_as user or both: it drives the signed-in user's desktop, so one at a time.
// A job with no lane runs beside anything but an exclusive job. The server leases by the same rules (server/modules/jobs/lanes.js:
// keep the lists and the two patterns equal); the shared cases are tests/Itcc.Agent.Tests/Vectors/job_lanes.json. The agent applies
// them itself as well, so a server that leases two installers (an old one, a bug) still cannot make them run together.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Itcc.Agent.Tools;

[Flags]
public enum JobLane
{
    None = 0,
    Desktop = 1,
    Exclusive = 2,
    Install = 4,
}

public static partial class JobLanes
{
    public static readonly IReadOnlySet<string> ExclusiveTools = new HashSet<string>(StringComparer.Ordinal) { "sys.agent_update", "sys.reboot", "sys.signout_user" };
    public static readonly IReadOnlySet<string> InstallTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "app.install", "app.install_m365", "app.update", "app.uninstall", "office.repair", "office.update_now",
        "office.gethelp_fix", "printer.stage_driver", "sys.winget_ready", "teams.provision_new", "wu.download", "wu.install",
    };
    public const string AdhocTool = "adhoc.powershell";

    [GeneratedRegex(@"\bmsiexec\b|\.ms[ip]\b|\bsetup\.exe\b|\bwinget(\.exe)?\s+(install|upgrade|uninstall|repair|import)\b|\b(Install|Uninstall|Update|Repair)-WinGetPackage\b|OfficeC2RClient|ClickToRun|\bAdd-Appx(Provisioned)?Package\b|\bwusa(\.exe)?\b|/add-package\b|/add-driver\b|\bInstall-WindowsUpdate\b|/qn\b|/quiet\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstallerText();

    [GeneratedRegex(@"\b(Restart|Stop)-Computer\b|\bshutdown(\.exe)?\s+[/-][rsgpe]\b|\blogoff(\.exe)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RestartText();

    /// <summary>The lanes of a tool run: its name and run_as from the signed manifest, and (for an ad-hoc script) its parameters.</summary>
    public static JobLane Of(string toolName, string? runAs, JsonObject? parameters)
    {
        var lanes = JobLane.None;
        if (ExclusiveTools.Contains(toolName)) lanes |= JobLane.Exclusive;
        if (InstallTools.Contains(toolName)) lanes |= JobLane.Install;
        if (runAs is "user" or "both") lanes |= JobLane.Desktop;
        if (toolName == AdhocTool && parameters?["script"] is JsonValue v && v.TryGetValue<string>(out var script))
        {
            if (RestartText().IsMatch(script)) lanes |= JobLane.Exclusive;
            if (InstallerText().IsMatch(script)) lanes |= JobLane.Install;
        }
        return lanes;
    }

    /// <summary>The lanes as the server and the shared vectors write them: sorted lower-case names.</summary>
    public static IReadOnlyList<string> Names(JobLane lanes)
    {
        var names = new List<string>();
        if (lanes.HasFlag(JobLane.Desktop)) names.Add("desktop");
        if (lanes.HasFlag(JobLane.Exclusive)) names.Add("exclusive");
        if (lanes.HasFlag(JobLane.Install)) names.Add("install");
        return names;
    }
}

/// <summary>
/// Which runs may start now (JobLanes): at most <c>slots</c> at once, one per lane, an exclusive run alone. An exclusive run that
/// waits stops new runs from starting until it has had its turn. Waiters are let in in arrival order where their lanes allow.
/// </summary>
public sealed class JobGate(int slots)
{
    private readonly object _gate = new();
    private readonly List<JobLane> _running = [];
    private readonly LinkedList<(JobLane Lanes, TaskCompletionSource<IDisposable> Turn)> _waiting = new();

    public int Slots { get; } = Math.Max(1, slots);

    /// <summary>How many runs hold a place now.</summary>
    public int Running { get { lock (_gate) return _running.Count; } }

    /// <summary>Waits for a place for a run of these lanes; dispose the answer when the run is over.</summary>
    public Task<IDisposable> EnterAsync(JobLane lanes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var turn = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<(JobLane, TaskCompletionSource<IDisposable>)> node;
        lock (_gate) node = _waiting.AddLast((lanes, turn));
        Admit();
        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(() =>
            {
                bool removed;
                lock (_gate)
                {
                    removed = node.List is not null;
                    if (removed) _waiting.Remove(node);
                }
                if (removed)
                {
                    turn.TrySetCanceled(ct);
                    Admit();            // an exclusive run that stopped waiting may have held others back
                }
            });
            _ = turn.Task.ContinueWith(_ => reg.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return turn.Task;
    }

    private bool Fits(JobLane lanes, List<JobLane> running)
    {
        if (running.Count >= Slots) return false;
        if (lanes.HasFlag(JobLane.Exclusive)) return running.Count == 0;
        foreach (var r in running)
            if (r.HasFlag(JobLane.Exclusive) || (r & lanes) != JobLane.None) return false;
        return true;
    }

    private Place Take(JobLane lanes)
    {
        _running.Add(lanes);
        return new Place(this, lanes);
    }

    private void Leave(JobLane lanes)
    {
        lock (_gate) _running.Remove(lanes);
        Admit();
    }

    /// <summary>Lets in every waiter that fits, oldest first; nothing passes a waiting exclusive run, and a lane keeps its order.</summary>
    private void Admit()
    {
        var admitted = new List<(TaskCompletionSource<IDisposable> Turn, Place Place)>();
        lock (_gate)
        {
            var heldBack = JobLane.None;
            for (var n = _waiting.First; n is not null;)
            {
                var next = n.Next;
                var (lanes, turn) = n.Value;
                if (lanes.HasFlag(JobLane.Exclusive))
                {
                    if (_running.Count == 0 && heldBack == JobLane.None)
                    {
                        _waiting.Remove(n);
                        admitted.Add((turn, Take(lanes)));
                    }
                    break;
                }
                if ((lanes & heldBack) == JobLane.None && Fits(lanes, _running))
                {
                    _waiting.Remove(n);
                    admitted.Add((turn, Take(lanes)));
                }
                else heldBack |= lanes;
                n = next;
            }
        }
        foreach (var (turn, place) in admitted)
            if (!turn.TrySetResult(place)) place.Dispose();      // cancelled in between: give the place back
    }

    private sealed class Place(JobGate gate, JobLane lanes) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Leave(lanes);
        }
    }
}
