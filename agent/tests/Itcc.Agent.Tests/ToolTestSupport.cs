// Helpers for the tool runner tests: FakeProcessRunner (scripted stdout / exit code / timeout, recording what it was asked
// to run and the params file it got, and capping output like the real runner) and ToolRig (an enrolled, approved agent
// against the fake server with tools in its signed manifest and scripts to serve, and jobs shaped like the server's offer).
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Agent.Tools.Verification;
using Itcc.Shared;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public sealed class FakeProcessRunner : IProcessRunner
{
    public sealed record Call(ProcessRequest Request, string ParamsJson, string Script, bool ParamsFileExisted);

    public string Name => "fake";
    public string? Unavailable { get; set; }
    public List<Call> Calls { get; } = [];
    public int Running;
    public int MaxRunning;
    /// <summary>What the "process" does; by default prints a good result.</summary>
    public Func<ProcessRequest, CancellationToken, Task<ProcessOutcome>> Handler { get; set; } = (_, _) => Task.FromResult(Exit(0, Result("{\"ok\":true}")));

    public static string Result(string json) => $"working...\nITCC_RESULT {json}\n";

    /// <summary>An outcome whose output went through the same 256 K capture as the real runner.</summary>
    public static ProcessOutcome Exit(int code, string stdout, string stderr = "")
    {
        var o = new CappedText();
        o.Append(stdout);
        var e = new CappedText();
        e.Append(stderr);
        return new ProcessOutcome { ExitCode = code, Stdout = o.ToString(), Stderr = e.ToString(), StdoutTruncated = o.Truncated, StderrTruncated = e.Truncated, Duration = TimeSpan.FromMilliseconds(42) };
    }

    public async Task<ProcessOutcome> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref Running);
        lock (Calls)
        {
            MaxRunning = Math.Max(MaxRunning, now);
            var exists = File.Exists(request.ParamsFile);
            Calls.Add(new Call(request, exists ? File.ReadAllText(request.ParamsFile) : "", File.ReadAllText(request.ScriptPath), exists));
        }
        try
        {
            return await Handler(request, ct);
        }
        finally
        {
            Interlocked.Decrement(ref Running);
        }
    }
}

public sealed class ToolRig : IDisposable
{
    public FakeProcessRunner Runner { get; } = new();
    /// <summary>The runner of runtime "pwsh7" tools (backlog 2.10), separate from the Windows PowerShell one so a test sees which ran.</summary>
    public FakeProcessRunner Pwsh7 { get; } = new();
    public FakeProbes Probes { get; } = new();
    public AgentRig Rig { get; }
    public FakeItccServer Server => Rig.Server;

    private ToolRig(IProcessRunner? realRunner, ToolRunnerSettings? settings, Itcc.Agent.Updates.IUpdateAgent? updates, IProcessRunner? realPwsh7) =>
        Rig = new AgentRig(processRunner: realRunner ?? Runner, probes: Probes, runnerSettings: settings, updates: updates, pwsh7Runner: realPwsh7 ?? Pwsh7);

    /// <param name="realRunner">A real PowerShell runner instead of the fake one (integration tests).</param>
    /// <param name="settings">Tool runner settings (e.g. a short HelperAttachWait).</param>
    /// <param name="updates">A Windows Update Agent for the wu.* tools (FakeUpdateAgent).</param>
    /// <param name="realPwsh7">A real PowerShell 7 runner for runtime "pwsh7" tools instead of <see cref="Pwsh7"/>.</param>
    public static async Task<ToolRig> CreateAsync(IProcessRunner? realRunner = null, ToolRunnerSettings? settings = null, Itcc.Agent.Updates.IUpdateAgent? updates = null,
        IProcessRunner? realPwsh7 = null)
    {
        var t = new ToolRig(realRunner, settings, updates, realPwsh7);
        await t.Rig.EnrolActiveAsync();
        return t;
    }

    /// <summary>Adds a tool to the signed manifest (version as text, like the server) and serves its script.</summary>
    public string AddTool(string name, string version = "1", string script = "Emit-Result @{ ok = $true }\r\n", JsonObject? paramsSchema = null,
        JsonNode? verify = null, string runAs = "system", string kind = "powershell", int timeoutS = 120, JsonObject? outputSchema = null, bool? needsUser = null,
        string? runtime = null)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(script);
        var sha = kind == "powershell" ? Sha256.Hex(bytes) : null;
        var entry = new JsonObject
        {
            ["name"] = name, ["version"] = version, ["sha256"] = sha, ["tier"] = "R1", ["run_as"] = runAs, ["kind"] = kind, ["entry"] = "run.ps1",
            ["timeout_s"] = timeoutS, ["idempotent"] = true,
            ["params_schema"] = paramsSchema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["required"] = new JsonArray(), ["additionalProperties"] = false },
            ["verify"] = verify?.DeepClone() ?? new JsonObject { ["kind"] = "none", ["note"] = "test" },
            ["rollback"] = new JsonObject { ["kind"] = "none", ["note"] = "test" },
        };
        if (outputSchema is not null) entry["output_schema"] = outputSchema.DeepClone();
        if (needsUser is not null) entry["needs_user"] = needsUser.Value;
        if (runtime is not null) entry["runtime"] = runtime;
        Server.ManifestTools.Add(entry);
        if (kind == "powershell") Server.ToolScripts[(name, version)] = bytes;
        Server.ManifestVersion++;
        return sha ?? "";
    }

    /// <summary>A job as GET /agent/v1/jobs/next offers it: nested tool{} plus the flat copies for agent v0.</summary>
    public JsonObject Job(long id, string name, string version = "1", JsonObject? parameters = null, string runAs = "system", int attempt = 1,
        string? notAfter = null, JsonNode? consent = null, string? sha = null, string kind = "powershell", int timeoutS = 120, string? targetSid = null)
    {
        sha ??= Server.ToolScripts.TryGetValue((name, version), out var b) ? Sha256.Hex(b) : null;
        return new JsonObject
        {
            ["id"] = id, ["batch_id"] = 900 + id,
            ["tool"] = new JsonObject { ["name"] = name, ["version"] = version, ["sha256"] = sha, ["kind"] = kind, ["entry"] = "run.ps1", ["run_as"] = runAs, ["timeout_s"] = timeoutS },
            ["params"] = parameters ?? new JsonObject(),
            ["not_after"] = notAfter ?? DateTimeOffset.UtcNow.AddHours(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["attempt"] = attempt, ["consent"] = consent, ["is_test"] = false,
            ["tool_name"] = name, ["tool_version"] = version, ["run_as"] = runAs, ["timeout_s"] = timeoutS, ["target_sid"] = targetSid,
        };
    }

    /// <summary>Offers the job and lets the agent poll once (lease, run, log, result).</summary>
    public async Task<(JsonObject? Result, Shared.Journal.JournalEntry Entry)> RunAsync(JsonObject job)
    {
        Server.OfferedJob = job;
        await Rig.Parts.Poller.PollOnceAsync(CancellationToken.None);
        Server.OfferedJob = null;
        var id = ((long)job["id"]!).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var result = Server.Results.Where(r => r.JobId == id).Select(r => r.Body).LastOrDefault();
        return (result, Rig.Parts.Journal.Get(id)!);
    }

    public void Dispose() => Rig.Dispose();
}

/// <summary>A test that needs a real PowerShell: Windows PowerShell on Windows, pwsh elsewhere; skipped with a reason when there is none.</summary>
public sealed class PowerShellFactAttribute : FactAttribute
{
    public PowerShellFactAttribute()
    {
        if (RealPowerShell.Runner() is null) Skip = "no PowerShell here (Windows PowerShell on Windows, or pwsh on PATH / ~/.dotnet/tools): real-script test skipped";
    }
}

public static class RealPowerShell
{
    public static IProcessRunner? Runner()
    {
        if (OperatingSystem.IsWindows())
        {
            var windows = new WindowsPowerShellRunner();
            if (windows.Unavailable is null) return windows;
        }
        var pwsh = new PwshRunner();
        return pwsh.Unavailable is null ? pwsh : null;
    }
}

/// <summary>The server team's files under the repo's tools/ folder, read only (contract tests: the agent against the real tool.json).</summary>
public static class RepoTools
{
    /// <summary>
    /// The repo root, found by walking up from the test folder and recognised by what it holds (tools/README.md,
    /// tools/_lib/header.ps1, agent/Itcc.sln), never by the folder's name: the same tests run in the ITCC server's repo and in the
    /// public agent repo, which carries a copy of the tool files they read.
    /// </summary>
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "README.md"))
                && File.Exists(Path.Combine(dir.FullName, "tools", "_lib", "header.ps1"))
                && File.Exists(Path.Combine(dir.FullName, "agent", "Itcc.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException(
            "repo root (tools/README.md, tools/_lib/header.ps1, agent/Itcc.sln) not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The repo's tools/ folder.</summary>
    public static string Folder() => Path.Combine(Root(), "tools");

    /// <summary>tools/&lt;name&gt;/&lt;version&gt;/tool.json.</summary>
    public static JsonObject ToolJson(string name, string version) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Folder(), name, version, "tool.json")))!.AsObject();
}

/// <summary>
/// A clock and timers that move only when the test says so (TimeProvider, the keep-alive's ToolRunnerSettings.KeepAliveTime):
/// Advance fires every timer that falls due, so a keep-alive test counts posts per step instead of guessing how many a busy
/// machine manages in real time.
/// </summary>
public sealed class ManualTime : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private readonly DateTimeOffset _start = new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero);
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_gate) return _ticks; }
    public override DateTimeOffset GetUtcNow() { lock (_gate) return _start.AddTicks(_ticks); }

    /// <summary>Timers armed now (e.g. the keep-alive waiting for its next look).</summary>
    public int Armed { get { lock (_gate) return _timers.Count(t => t.DueAt is not null); } }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock on and runs the callback of every timer that fell due (outside the lock, in due order).</summary>
    public void Advance(TimeSpan by)
    {
        List<Timer> due;
        lock (_gate)
        {
            _ticks += by.Ticks;
            due = _timers.Where(t => t.DueAt <= _ticks).OrderBy(t => t.DueAt).ToList();
            foreach (var t in due) t.DueAt = t.Period is { } p ? _ticks + p : null;
        }
        foreach (var t in due) t.Fire();
    }

    private sealed class Timer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? DueAt;
        public long? Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (!owner._timers.Contains(this)) owner._timers.Add(this);
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + Math.Max(0, dueTime.Ticks);
                Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period.Ticks;
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._gate) owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Waits (real time, generously) for something another thread does: the test fails with <paramref name="what"/> if it never happens.</summary>
public static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string what, int seconds = 30)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out after {seconds} s waiting for: {what}");
            await Task.Delay(10);
        }
    }
}
