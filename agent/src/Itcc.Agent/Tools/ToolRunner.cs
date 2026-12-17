// The tool runner (planning/06 9.2, 03 5.3 and 6.4): takes one leased job and carries it through
//   checks that need nothing to run (not_after → expired; a malformed consent → bad_consent; the tool version and sha256
//   must be in the SIGNED manifest, refreshed once if not; params against the manifest's params_schema; script downloaded
//   and sha256-checked; a package the params name must be in the manifest's packages with the same sha256) → the user it concerns (target_sid, else the active console user) when it asks consent or has a
//   per-user part → consent asked of that user through their helper, at execution time, never cached (allow → run and
//   keep the answer as evidence; deny / timeout / nobody there → declined_by_user, nothing runs) → the package downloaded
//   and hash-checked three ways, its path set as params.package_path (task 0.5b; a second package, the ITCC mirror, the same way
//   as params.mirror_path, Phase 2) → journal "started" →
//   progress 10 % → run with a timeout (process tree killed): as SYSTEM, as the user through the helper (run_as user), or
//   SYSTEM then user (run_as both) → parse the ITCC_RESULT line → check the output → verify (the job's own rule when the
//   offer says verify_source "job", else the signed manifest's) → journal "finished" with the result → POST log → POST
//   result (retried until the server takes it or answers 409) → for sys.agent_update, end the agent so ITCC Host switches
//   (task 0.6). What a job says about its tool
//   (kind, run_as, timeout, sha256) is not signed, so the manifest's values are the ones used. Since 16 Dec 2026 a few jobs
//   run at once (MaxParallelJobs), kept apart by their lanes (JobLanes: one installer, one desktop job, an exclusive job alone);
//   a job takes its place in the JobGate once its tool is prepared, before consent. Errors are "code: detail" (the code first). Backlog 2.10: the signed entry's runtime picks the PowerShell (winps =
//   Windows PowerShell 5.1, pwsh7 = ITCC's own PowerShell 7, SYSTEM only); a pwsh7 tool whose PowerShell 7 is missing or broken
//   fails runtime_missing and never falls back to Windows PowerShell.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Api;
using Itcc.Agent.Sessions;
using Itcc.Agent.Tools.Verification;
using Itcc.Shared;
using Itcc.Shared.Helper;
using Itcc.Shared.Journal;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools;

public sealed class ToolRunnerSettings
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(2);
    /// <summary>Rounds of "server unreachable" before the result is left to JobPoller's flush (each round already tries 3 times).</summary>
    public int MaxReportRounds { get; init; } = 5;
    /// <summary>The server's result output limit (itcc/server/modules/jobs OUTPUT_MAX_BYTES).</summary>
    public int MaxOutputBytes { get; init; } = 256 * 1024;
    /// <summary>How long a job waits for the target user's helper to attach (it may be starting) before it gives up.</summary>
    public TimeSpan HelperAttachWait { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Package downloads larger than this post progress at 25, 50 and 75 %.</summary>
    public long DownloadMilestonesAbove { get; init; } = 50L * 1024 * 1024;
    /// <summary>
    /// The server's lease grace (itcc/server/modules/jobs LEASE_GRACE_S): a job's lease_until = the time it was leased +
    /// the tool's timeout_s + this, and progress posts do not move it.
    /// </summary>
    public TimeSpan LeaseGrace { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Kept free at the end of the lease for the log and the result: a run is cut short to end this long before the lease does.</summary>
    public TimeSpan ResultMargin { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>
    /// While a tool runs, the last progress is posted again when none was posted for this long (so a long wu.install or
    /// Office install shows as alive at least every 5 minutes). It does not extend the server's lease.
    /// </summary>
    public TimeSpan ProgressKeepAlive { get; init; } = TimeSpan.FromMinutes(4);
    /// <summary>
    /// The keep-alive's clock and timer: how old the last progress is, when to look again, how long the run has taken.
    /// Tests pass a manual one and move it on themselves, so what the keep-alive posts does not depend on how fast the
    /// machine's scheduler is (CI run 38055546468: a busy Windows runner never woke a 100 ms real-time keep-alive in 600 ms).
    /// </summary>
    public TimeProvider KeepAliveTime { get; init; } = TimeProvider.System;
    /// <summary>
    /// How many jobs run at once (16 Dec 2026; JobLanes keeps installers, desktop jobs and exclusive jobs apart). The poller asks
    /// the server for work while fewer run and tells it this number (jobs/next?slots=N; the server caps it at 4).
    /// </summary>
    public int MaxParallelJobs { get; init; } = 3;
}

/// <summary>The verification rule a run is checked with when it is not the manifest's: the job's own (verify_source "job").</summary>
public sealed record VerifyChoice(JsonNode? Rule, string Label);

/// <summary>A job's consent request (R2 tools): asked of the target user with this title, text and countdown.</summary>
public sealed record ConsentRequest(string Title, string Text, int TimeoutS)
{
    public const string DefaultTitle = "GOLDNET IT Control Centre";
    public const int DefaultTimeoutS = 120;

    /// <summary>Null when the job asks no consent (none, or required is not true); Error when the request is malformed.</summary>
    public static (ConsentRequest? Request, string? Error) From(JsonObject? consent)
    {
        if (consent is null || consent["required"] is not JsonValue r || r.GetValueKind() != JsonValueKind.True) return (null, null);
        var title = consent["title"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? t.GetValue<string>() : DefaultTitle;
        if (!HelperMessages.PlainText(title, 1, HelperMessages.MaxTitle)) return (null, $"bad_consent: title must be 1..{HelperMessages.MaxTitle} characters of plain text");
        var text = consent["text"] is JsonValue x && x.GetValueKind() == JsonValueKind.String ? x.GetValue<string>() : null;
        if (!HelperMessages.Text(text, 1, HelperMessages.MaxConsentText)) return (null, $"bad_consent: text must be 1..{HelperMessages.MaxConsentText} characters");
        var timeout = DefaultTimeoutS;
        if (consent["timeout_s"] is { } n)
        {
            if (n is not JsonValue v || !v.TryGetValue<int>(out timeout)) return (null, "bad_consent: timeout_s must be a whole number of seconds");
            timeout = Math.Clamp(timeout, HelperMessages.MinConsentTimeoutS, HelperMessages.MaxConsentTimeoutS);
        }
        return (new ConsentRequest(title, text!, timeout), null);
    }
}

/// <summary>The outcome of running a tool, before it becomes a job result.</summary>
public sealed record ToolExecution(string Status, string? Error, int? ExitCode, JsonObject? Output, JsonObject? Verify,
    string Stdout, string Stderr, TimeSpan Duration, bool RanProcess, bool ExitForUpdate = false);

/// <summary>
/// A tool ready to run: its signed manifest entry, checked params, script path (PowerShell) and timeout; the job's own
/// verify rule when it has one, and the packages it needs (downloaded before the run, which adds params.package_path and,
/// for the ITCC mirror, params.mirror_path).
/// </summary>
public sealed record PreparedTool(ManifestTool Tool, JsonObject Params, string? ScriptPath, TimeSpan Timeout, IReadOnlyList<string> Notes,
    VerifyChoice? Verify = null, IReadOnlyList<PackageNeed>? Packages = null, IProcessRunner? Process = null)
{
    /// <summary>The tool runs in ITCC's PowerShell 7 (runtime pwsh7, backlog 2.10).</summary>
    public bool OnPwsh7 => Tool.Kind == "powershell" && Tool.Runtime == ToolRuntimes.Pwsh7;

    public bool NeedsPackages => Packages is { Count: > 0 };
}

public sealed class ToolRunner(
    ApiClient api,
    IJobJournal journal,
    ManifestStore manifests,
    Func<CancellationToken, Task<bool>> refreshManifest,
    ToolStore store,
    IProcessRunner runner,
    IVerificationProbes probes,
    NativeTools natives,
    string tmpDirectory,
    IClock clock,
    ILogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    ToolRunnerSettings? settings = null,
    IUserHelpers? helpers = null,
    AgentEvents? events = null,
    PackageStore? packages = null,
    Action<int, string>? requestExit = null,
    IProcessRunner? pwsh7Runner = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly ToolRunnerSettings _settings = settings ?? new ToolRunnerSettings();
    // Which jobs run now (JobLanes); the manifest refresh and script download, package downloads and consent questions go one at a time.
    private readonly JobGate _gate = new((settings ?? new ToolRunnerSettings()).MaxParallelJobs);
    private readonly SemaphoreSlim _prepare = new(1, 1);
    private readonly SemaphoreSlim _packages = new(1, 1);
    private readonly SemaphoreSlim _consent = new(1, 1);

    /// <summary>How many jobs may run at once (the poller's slots).</summary>
    public int MaxParallelJobs => _gate.Slots;

    public ResultReporter Reporter { get; } = new(api, journal, logger);
    public IProcessRunner ProcessRunner => runner;
    /// <summary>The runner of runtime "pwsh7" tools (ITCC's own PowerShell 7), or null when this agent has none.</summary>
    public IProcessRunner? Pwsh7Runner => pwsh7Runner;
    /// <summary>True once a self-update asked the agent to end: the job poller takes no more work.</summary>
    public bool ExitRequested { get; private set; }

    private sealed record Refusal(string Status, string Error, bool LeaseLost = false);

    private readonly IUserHelpers _helpers = helpers ?? new HelperHub();

    // ---- a job from the server -----------------------------------------------------------------------------------------

    /// <summary>Runs a job already leased in the journal (attempt <paramref name="attempt"/>) and reports it. Returns its journal entry.</summary>
    public async Task<JournalEntry> RunJobAsync(JobOffer job, int attempt, CancellationToken ct)
    {
        var received = clock.UtcNow;                    // about when the server leased it (the offer is the lease's answer)
        IDisposable? place = null;
        try
        {
            await RunJobCoreAsync(job, attempt, received, p => place = p, ct);
        }
        finally
        {
            place?.Dispose();                           // held to the very end: an agent update ends the agent before anything else starts
        }
        return journal.Get(job.Id)!;
    }

    private async Task RunJobCoreAsync(JobOffer job, int attempt, DateTimeOffset received, Action<IDisposable> holdPlace, CancellationToken ct)
    {
        var id = job.Id;
        var name = job.Tool?.Name ?? job.ToolName ?? job.ToolId ?? "";
        var version = job.Tool?.Version ?? ManifestTool.Text(job.ToolVersion) ?? "";
        JsonObject? evidence = null;
        var exitForUpdate = false;
        // A secret-output tool's real result (bitlocker.backup_key): held in memory only, posted once, never journaled (SecretOutput).
        JobResultRequest? live = null;
        try
        {
            var (consent, refusal) = JobOnlyChecks(job);
            PreparedTool? prepared = null;
            HelperTarget? target = null;
            if (refusal is null)
            {
                var (p, r) = await PrepareAsync(name, version, job.Tool?.Sha256, job.Tool?.RunAs ?? job.RunAs, job.Params, canRefresh: true, allowDownload: true, ct);
                prepared = p is null ? null : p with { Verify = JobVerify(job) };
                refusal = r;
            }
            if (refusal is null && prepared is not null)
            {
                // Its place among the running jobs (JobLanes, from the signed manifest's name and run_as and the parameters).
                var lanes = JobLanes.Of(prepared.Tool.Name, prepared.Tool.RunAs, prepared.Params);
                var entering = _gate.EnterAsync(lanes, ct);
                if (!entering.IsCompleted)
                    logger.LogInformation("Job {JobId} ({Tool}, lanes {Lanes}) waits for a running job to end", id, name, string.Join(",", JobLanes.Names(lanes)));
                holdPlace(await entering);
                if (ExitRequested)
                {
                    // An agent update is switching: not run; the journal keeps it leased and the next version reports it as interrupted.
                    logger.LogWarning("Job {JobId}: the agent is ending for an update; not run", id);
                    return;
                }
            }
            if (refusal is null && prepared is not null) (target, evidence, refusal) = await UserAndConsentAsync(job, attempt, prepared, consent, ct);
            if (refusal is null && prepared is { NeedsPackages: true })
                (prepared, refusal) = await FetchPackagesAsync(prepared!, (need, percent) => MilestoneAsync(id, attempt, percent, need, ct), allowDownload: true, ct);
            if (refusal is not null || prepared is null)
            {
                refusal ??= new Refusal("failed", "agent_error: nothing prepared");
                logger.LogWarning("Job {JobId} ({Tool} {Version}) not run: {Status} {Error}", id, name, version, refusal.Status, refusal.Error);
                journal.Finish(id, new JobResultRequest { Attempt = attempt, Status = refusal.Status, Error = Limit(refusal.Error), StartedAt = null, FinishedAt = Now(), Consent = evidence });
                if (refusal.LeaseLost)
                {
                    journal.MarkReported(id);
                    return;
                }
            }
            else
            {
                journal.MarkStarted(id);
                var startedAt = Now();
                if (await PostProgressAsync(id, attempt, 10, "starting", ct) == ReportOutcome.Dropped)
                {
                    // 409 lease_lost before anything ran: the server has given the job to another attempt; do not run it.
                    logger.LogWarning("Job {JobId}: the server no longer holds attempt {Attempt} for this PC; not run", id, attempt);
                    journal.Finish(id, new JobResultRequest { Attempt = attempt, Status = "failed", Error = "lease_lost: the server moved the job on before it started", StartedAt = startedAt, FinishedAt = Now(), Consent = evidence });
                    journal.MarkReported(id);
                    return;
                }
                prepared = WithinLease(prepared, job, received);
                logger.LogInformation("Job {JobId}: running {Tool} {Version} as {RunAs} (timeout {Seconds:0} s)", id, name, version, prepared.Tool.RunAs, prepared.Timeout.TotalSeconds);
                var alive = new LastProgress(10, "starting", _settings.KeepAliveTime);
                ToolExecution run;
                // The tool's own progress and the keep-alive post one at a time through `posting`, and the keep-alive reads the
                // latest progress only once it holds it: so a repeat can never overtake (or be sent with older text than) the
                // tool's newer progress. The run's end stops the keep-alive and waits for it before the log and result go.
                using var posting = new SemaphoreSlim(1, 1);
                using (var keepAlive = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    // On the thread pool, never on the caller's context: a tool that blocks the thread it was called on (a
                    // synchronous WUA call, a test framework's few context threads) must not stop the keep-alive from waking.
                    var loop = Task.Run(() => KeepAliveAsync(id, attempt, alive, posting, keepAlive.Token, ct), CancellationToken.None);
                    try
                    {
                        run = await RunPreparedAsync(prepared, target?.Channel, $"{id}-{attempt}", ct, async (percent, message) =>
                        {
                            await posting.WaitAsync(ct);
                            try
                            {
                                alive.Set(percent, message);
                                await PostProgressAsync(id, attempt, percent, message, ct, once: true);
                            }
                            finally
                            {
                                posting.Release();
                            }
                        });
                    }
                    finally
                    {
                        await keepAlive.CancelAsync();
                        await loop;
                    }
                }
                exitForUpdate = run.ExitForUpdate;
                var result = new JobResultRequest
                {
                    Attempt = attempt,
                    Status = run.Status,
                    ExitCode = run.ExitCode,
                    Output = run.Output,
                    Verify = run.Verify,
                    Error = Limit(run.Error),
                    StartedAt = startedAt,
                    FinishedAt = Now(),
                    Consent = evidence,
                };
                if (SecretOutput.IsSecret(prepared.Tool))
                {
                    // The real result stays in memory for the one post; the journal, the job log and this log get masked copies.
                    live = result;
                    result = SecretOutput.Redact(result);
                    run = run with
                    {
                        Error = SecretOutput.MaskText(run.Error),
                        Stdout = SecretOutput.MaskText(run.Stdout, resultLine: true) ?? "",
                        Stderr = SecretOutput.MaskText(run.Stderr, resultLine: true) ?? "",
                    };
                    logger.LogInformation("Job {JobId}: {Tool} output is secret: the journal and the job log keep a redacted copy; the result is posted from memory only", id, name);
                }
                logger.LogInformation("Job {JobId}: {Status}{Error} in {Ms} ms", id, run.Status, run.Error is null ? "" : $" ({run.Error})", (long)run.Duration.TotalMilliseconds);
                journal.Finish(id, result);
                if (run.RanProcess) await PostLogAsync(id, attempt, run, ct);
                if (consent is not null && target?.Channel is { } asked && (string?)evidence?["answer"] == ConsentAnswers.Allow)
                    await TellUserAsync(asked, consent.Title, run, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;          // the agent is stopping: the journal keeps leased/started, reported as interrupted after the restart
        }
        catch (Exception e) when (e is not DeviceRetiredException)
        {
            logger.LogError(e, "Job {JobId}: the agent failed while handling it", id);
            var entry = journal.Get(id);
            if (entry is not null && !JournalStates.IsTerminal(entry.State))
                journal.Finish(id, new JobResultRequest { Attempt = attempt, Status = "failed", Error = Limit($"agent_error: {e.GetType().Name}: {e.Message}"), StartedAt = entry.StartedAt, FinishedAt = Now(), Consent = evidence });
        }
        await ReportAsync(id, ct, live);
        live = null;
        if (exitForUpdate)
        {
            // The result is reported (or safe in the journal, which the new version sends at start-up): now end, so ITCC Host
            // switches to the version in pending.json at once instead of waiting for its grace period to run out.
            ExitRequested = true;
            logger.LogWarning("Job {JobId}: agent update ready; ending the agent (exit code {Code}) so ITCC Host switches to the new version", id, Runtime.AgentExitCodes.UpdatePending);
            requestExit?.Invoke(Runtime.AgentExitCodes.UpdatePending, $"job {id}: sys.agent_update");
        }
    }

    /// <summary>The job's own verify rule when the offer says verify_source "job"; otherwise null (the signed manifest's rule is used).</summary>
    private VerifyChoice? JobVerify(JobOffer job)
    {
        if (job.VerifySource != "job") return null;
        if (job.Verify is null)
        {
            logger.LogWarning("Job {JobId} says verify_source job but carries no rule; the tool's rule from the signed manifest is used", job.Id);
            return null;
        }
        var item = ManifestTool.Text(job.CatalogueItemId);
        return new VerifyChoice(job.Verify.DeepClone(), item is null ? "job rule" : $"job rule (catalogue item {item})");
    }

    /// <summary>
    /// Downloads the packages a prepared tool needs, in order, and adds each one's path param (package_path, mirror_path); a
    /// refusal when one cannot be had (then nothing runs).
    /// </summary>
    private async Task<(PreparedTool? Tool, Refusal? Refusal)> FetchPackagesAsync(PreparedTool prepared, Func<PackageNeed, int, Task<bool>>? milestone, bool allowDownload, CancellationToken ct)
    {
        if (packages is null) return (null, new Refusal("failed", "agent_error: this agent has no package store"));
        var withPaths = (JsonObject)prepared.Params.DeepClone();
        await _packages.WaitAsync(ct);                 // one download into the package store at a time (two jobs may name the same file)
        try
        {
            foreach (var need in prepared.Packages ?? [])
            {
                var got = await packages.EnsureAsync(need, milestone is null ? null : percent => milestone(need, percent), ct, allowDownload);
                if (!got.Ok) return (null, new Refusal("failed", got.Error!, LeaseLost: got.LeaseLost));
                withPaths[need.PathParam] = packages.PathOf(need);
                logger.LogInformation("Package {File} of item {Item} {How} ({Bytes} bytes) as {Param}", need.FileName, need.ItemId, got.FromCache ? "already stored" : "downloaded and checked", need.Size, need.PathParam);
            }
        }
        finally
        {
            _packages.Release();
        }
        return (prepared with { Params = withPaths }, null);
    }

    /// <summary>
    /// The run's time limit cut to what is left of the server's lease (leased at about <paramref name="received"/>, for the
    /// offer's timeout_s + LeaseGrace), less ResultMargin: consent and downloads came out of the same lease, and a run that
    /// outlives it gets its result refused (409 lease_lost). Never longer than the signed manifest's timeout; never under the
    /// runner's minimum. The offer's timeout_s is not signed, so it can only shorten a run.
    /// </summary>
    private PreparedTool WithinLease(PreparedTool prepared, JobOffer job, DateTimeOffset received)
    {
        var leaseS = job.Tool?.TimeoutS ?? job.TimeoutS ?? (int)ToolRunnerSettings.DefaultTimeout.TotalSeconds;
        var left = received + TimeSpan.FromSeconds(leaseS) + _settings.LeaseGrace - clock.UtcNow - _settings.ResultMargin;
        if (left >= prepared.Timeout) return prepared;
        var cut = left < ToolRunnerSettings.MinTimeout ? ToolRunnerSettings.MinTimeout : TimeSpan.FromSeconds(Math.Floor(left.TotalSeconds));
        logger.LogWarning("Job {JobId}: {Tool} may run {Cut:0} s, not {Full:0} s: the server's lease (timeout_s {Lease} + {Grace:0} s) is partly used by consent and downloads",
            job.Id, prepared.Tool.Name, cut.TotalSeconds, prepared.Timeout.TotalSeconds, leaseS, _settings.LeaseGrace.TotalSeconds);
        return prepared with { Timeout = cut };
    }

    /// <summary>The last progress a run posted and when (the keep-alive's clock): the keep-alive repeats it when it gets old.</summary>
    private sealed class LastProgress(int percent, string message, TimeProvider time)
    {
        private readonly object _gate = new();
        private (int Percent, string Message, long At) _now = (percent, message, time.GetTimestamp());

        public (int Percent, string Message, TimeSpan Age) Get()
        {
            lock (_gate) return (_now.Percent, _now.Message, time.GetElapsedTime(_now.At));
        }

        public void Set(int percent, string message)
        {
            lock (_gate) _now = (percent, message, time.GetTimestamp());
        }

        /// <summary>Posted again just now (the text stays the tool's own).</summary>
        public void Touch()
        {
            lock (_gate) _now = (_now.Percent, _now.Message, time.GetTimestamp());
        }
    }

    /// <summary>
    /// While a run goes on, posts the last progress again whenever none was posted for ProgressKeepAlive, with how long the
    /// run has taken; stops when the run ends (<paramref name="stop"/>) or the server says the attempt is no longer this PC's
    /// (409). It posts only while it holds <paramref name="posting"/> and reads the progress after taking it, so it always
    /// repeats the newest progress, never one older than what the tool already sent. A repeat already on its way when the run
    /// ends is finished (it is sent with <paramref name="agentStopping"/>, not <paramref name="stop"/>): the caller waits for
    /// this loop before it posts the result, so the result is always the last thing the server gets.
    /// </summary>
    private async Task KeepAliveAsync(string id, int attempt, LastProgress last, SemaphoreSlim posting, CancellationToken stop, CancellationToken agentStopping)
    {
        var every = _settings.ProgressKeepAlive;
        if (every <= TimeSpan.Zero) return;
        var time = _settings.KeepAliveTime;
        var started = time.GetTimestamp();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var age = last.Get().Age;
                if (age < every)
                {
                    await Task.Delay(every - age, time, stop).ConfigureAwait(false);
                    continue;
                }
                await posting.WaitAsync(stop).ConfigureAwait(false);
                try
                {
                    if (stop.IsCancellationRequested) return;            // the run ended while we waited for the tool's post
                    var (percent, message, now) = last.Get();               // the newest progress, read while no one else posts
                    if (now < every) continue;                              // the tool posted meanwhile: wait from that post
                    var minutes = (int)time.GetElapsedTime(started).TotalMinutes;
                    var text = $"{(message.Length > 300 ? message[..300] : message)} (still running, {(minutes < 1 ? "under a minute" : minutes == 1 ? "1 minute" : $"{minutes} minutes")})";
                    last.Touch();
                    if (await PostProgressAsync(id, attempt, percent, text, agentStopping, once: true).ConfigureAwait(false) == ReportOutcome.Dropped)
                    {
                        logger.LogWarning("Job {JobId}: the server no longer holds attempt {Attempt} (lease ran out?); the run goes on, its result may be refused", id, attempt);
                        return;
                    }
                }
                finally
                {
                    posting.Release();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // the run ended (or the agent is stopping)
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogWarning("Job {JobId}: keep-alive progress stopped: {Error}", id, e.Message);
        }
    }

    /// <summary>A download milestone as job progress; false = the server moved the job on (409), so the download stops.</summary>
    private async Task<bool> MilestoneAsync(string id, int attempt, int percent, PackageNeed need, CancellationToken ct) =>
        await PostProgressAsync(id, attempt, percent, $"downloading {need.FileName}: {percent} %", ct, once: true) != ReportOutcome.Dropped;

    /// <summary>The checks only a job has: its deadline and the shape of its consent request.</summary>
    private (ConsentRequest? Consent, Refusal? Refusal) JobOnlyChecks(JobOffer job)
    {
        if (job.NotAfter is { Length: > 0 } notAfter)
        {
            if (DateTimeOffset.TryParse(notAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deadline))
            {
                if (deadline <= clock.UtcNow) return (null, new Refusal("expired", $"not_after_passed: the job had to start before {notAfter}"));
            }
            else logger.LogWarning("Job {JobId}: not_after '{NotAfter}' is not a date; ignored", job.Id, notAfter);
        }
        var (consent, error) = ConsentRequest.From(job.Consent);
        if (error is not null) return (null, new Refusal("failed", error));
        if (job.TargetSid is { Length: > 0 } sid && !HelperMessages.IsSid(sid)) return (null, new Refusal("failed", "bad_target_sid: target_sid is not a Windows SID"));
        return (consent, null);
    }

    /// <summary>
    /// Finds the user a job concerns (when it asks consent or has a per-user part) and asks their consent. Returns the
    /// target (its Channel is the helper to use), the consent evidence for the result, or why the job does not run.
    /// </summary>
    private async Task<(HelperTarget? Target, JsonObject? Evidence, Refusal? Refusal)> UserAndConsentAsync(JobOffer job, int attempt, PreparedTool prepared,
        ConsentRequest? consent, CancellationToken ct)
    {
        var tool = prepared.Tool;
        if (consent is null && tool.RunAs == "system") return (null, null, null);
        var target = await _helpers.ResolveAsync(job.TargetSid, _settings.HelperAttachWait, ct, consoleFallback: tool.RunAs == "system");
        if (target.NoUser)
        {
            var nobody = new ConsentOutcome(ConsentAnswers.NoUser, job.TargetSid is { Length: > 0 } ? job.TargetSid : null, clock.UtcNow, target.Reason).Evidence();
            if (tool.RunAs == "user") return (target, nobody, new Refusal("declined_by_user", $"no_user: {target.Reason}; this tool runs as the signed-in user"));
            if (tool.NeedsUser) return (target, nobody, new Refusal("declined_by_user", $"no_user: {target.Reason}; this tool needs a user (needs_user)"));
            logger.LogInformation("Job {JobId}: nobody to ask ({Reason}); the tool does not need a user, so it runs{Part}", job.Id, target.Reason,
                tool.RunAs == "both" ? " (SYSTEM part only)" : "");
            return (target, consent is null ? null : nobody, null);
        }
        if (target.Channel is null) return (target, null, new Refusal("failed", $"helper_unavailable: {target.Reason}"));
        if (consent is null) return (target, null, null);

        if (await PostProgressAsync(job.Id, attempt, 5, "asking the user", ct) == ReportOutcome.Dropped)
            return (target, null, new Refusal("failed", "lease_lost: the server moved the job on before the user was asked", LeaseLost: true));
        var helper = target.Channel;
        var session = target.Session!;
        var who = helper.Identity?.Sid ?? session.Sid;
        events?.Enqueue(AgentEventKinds.ConsentShown, new JsonObject
        {
            ["job_id"] = job.Id, ["attempt"] = attempt, ["tool"] = tool.Name, ["sid"] = who, ["session_id"] = session.SessionId, ["timeout_s"] = consent.TimeoutS,
        });
        await FlushEventsAsync(ct);
        logger.LogInformation("Job {JobId}: asking {User} (session {Session}) for consent", job.Id, session.Username, session.SessionId);
        ConsentOutcome answer;
        await _consent.WaitAsync(ct);                  // one question on the user's screen at a time
        try
        {
            answer = await helper.AskConsentAsync(consent.Title, consent.Text, consent.TimeoutS, ct);
        }
        finally
        {
            _consent.Release();
        }
        var evidence = answer.Evidence();
        var answered = new JsonObject { ["job_id"] = job.Id, ["attempt"] = attempt, ["tool"] = tool.Name, ["sid"] = who, ["answer"] = answer.Answer, ["at"] = evidence["at"]!.DeepClone() };
        if (answer.Detail is not null) answered["detail"] = answer.Detail;
        events?.Enqueue(AgentEventKinds.ConsentAnswered, answered);
        await FlushEventsAsync(ct);
        logger.LogInformation("Job {JobId}: the user answered {Answer}{Detail}", job.Id, answer.Answer, answer.Detail is null ? "" : $" ({answer.Detail})");
        return answer.Answer switch
        {
            ConsentAnswers.Allow => (target, evidence, null),
            ConsentAnswers.Deny => (target, evidence, new Refusal("declined_by_user", "deny: the user chose Not now")),
            ConsentAnswers.Timeout => (target, evidence, new Refusal("declined_by_user", $"timeout: the user did not answer within {consent.TimeoutS} s")),
            _ => (target, evidence, new Refusal("declined_by_user", $"no_user: {answer.Detail ?? "nobody answered"}")),
        };
    }

    private async Task FlushEventsAsync(CancellationToken ct)
    {
        if (events is null) return;
        try { await events.FlushAsync(ct); }
        catch (Exception e) when (e is ApiException and not DeviceRetiredException) { logger.LogDebug("Events not sent: {Error}", e.Message); }
    }

    /// <summary>After a run the user allowed: a short toast with how it went (best effort).</summary>
    private async Task TellUserAsync(IHelperChannel helper, string title, ToolExecution run, CancellationToken ct)
    {
        var worked = run.Status == "succeeded" && (run.Verify is null || run.Verify["ok"] is JsonValue ok && ok.GetValueKind() == JsonValueKind.True);
        try { await helper.NotifyAsync(title, worked ? "Done." : "This did not work. The IT team can see what happened.", ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or HelperLostException) { logger.LogDebug("Toast not shown: {Error}", e.Message); }
    }

    // ---- shared by jobs and the run-tool command ---------------------------------------------------------------------

    private async Task<(PreparedTool? Tool, Refusal? Refusal)> PrepareAsync(string name, string version, string? jobSha, string? jobRunAs,
        JsonObject? parameters, bool canRefresh, bool allowDownload, CancellationToken ct)
    {
        // One at a time: jobs that run together must not refresh the manifest or download the same script at the same moment.
        await _prepare.WaitAsync(ct);
        try
        {
            return await PrepareCoreAsync(name, version, jobSha, jobRunAs, parameters, canRefresh, allowDownload, ct);
        }
        finally
        {
            _prepare.Release();
        }
    }

    private async Task<(PreparedTool? Tool, Refusal? Refusal)> PrepareCoreAsync(string name, string version, string? jobSha, string? jobRunAs,
        JsonObject? parameters, bool canRefresh, bool allowDownload, CancellationToken ct)
    {
        if (!ToolStore.IsSafeName(name) || !ToolStore.IsSafeName(version))
            return (null, new Refusal("failed", $"unsafe_tool_name: tool name/version must be plain [A-Za-z0-9._-] text"));

        var expectedSha = jobSha?.Trim().ToLowerInvariant();
        bool Agrees(ManifestTool t) => expectedSha is null || t.Sha256 == expectedSha;
        var (tool, error) = manifests.Find(name, version);
        if ((tool is null || !Agrees(tool)) && canRefresh)
        {
            logger.LogInformation("{Tool} {Version} is not in the stored manifest as the job names it; fetching the manifest again", name, version);
            await refreshManifest(ct);
            (tool, error) = manifests.Find(name, version);
        }
        if (tool is null) return (null, new Refusal("failed", $"tool_not_in_manifest: {error}"));
        if (!Agrees(tool)) return (null, new Refusal("failed", $"tool_not_in_manifest: the job's sha256 {expectedSha} is not the signed manifest's {tool.Sha256}"));

        var notes = new List<string>();
        if (tool.RunAs is not ("system" or "user" or "both")) return (null, new Refusal("failed", $"bad_run_as: the manifest says run_as '{tool.RunAs}'"));
        if (tool.Kind == "native" && tool.RunAs != "system") return (null, new Refusal("failed", $"bad_run_as: a native tool runs as SYSTEM only, the manifest says {tool.RunAs}"));
        if (jobRunAs is not null && jobRunAs != tool.RunAs) logger.LogWarning("{Tool} {Version}: the job says run_as {Job}, the signed manifest {Manifest}; the manifest wins", name, version, jobRunAs, tool.RunAs);

        var check = ParamsValidator.Check(tool.ParamsSchema, parameters);
        if (!check.Ok) return (null, new Refusal("failed", $"bad_params: {check.Summary()}"));
        var (package, packageError) = PackageStore.Check(parameters ?? new JsonObject(), manifests);
        if (packageError is not null && canRefresh && (packageError.StartsWith("package_not_in_manifest:", StringComparison.Ordinal)
            || packageError.StartsWith("mirror_not_downloaded:", StringComparison.Ordinal) || packageError.StartsWith("package_hash:", StringComparison.Ordinal)))
        {
            logger.LogInformation("The stored manifest does not list the job's package as it names it; fetching the manifest again");
            await refreshManifest(ct);
            (package, packageError) = PackageStore.Check(parameters ?? new JsonObject(), manifests);
        }
        if (packageError is not null) return (null, new Refusal("failed", packageError));
        var timeout = TimeSpan.FromSeconds(tool.TimeoutS ?? (int)ToolRunnerSettings.DefaultTimeout.TotalSeconds);
        timeout = timeout < ToolRunnerSettings.MinTimeout ? ToolRunnerSettings.MinTimeout : timeout > ToolRunnerSettings.MaxTimeout ? ToolRunnerSettings.MaxTimeout : timeout;
        var cleanParams = (JsonObject)(parameters ?? new JsonObject()).DeepClone();

        switch (tool.Kind)
        {
            case "native":
                if (!NativeTools.Knows(tool.Name)) return (null, new Refusal("failed", $"unknown_native_tool: this agent has no built-in tool {tool.Name}"));
                return (new PreparedTool(tool, cleanParams, null, timeout, notes, Packages: package), null);
            case "powershell":
                if (tool.Entry != ToolStore.ScriptFileName) return (null, new Refusal("failed", $"unsupported_entry: only {ToolStore.ScriptFileName} is supported, the manifest says {tool.Entry}"));
                var (process, runtimeRefusal) = ProcessFor(tool);
                if (runtimeRefusal is not null) return (null, runtimeRefusal);
                var fetch = await store.EnsureAsync(tool.Name, tool.Version, tool.Sha256, ct, allowDownload);
                if (!fetch.Ok) return (null, new Refusal("failed", fetch.Error!));
                return (new PreparedTool(tool, cleanParams, fetch.ScriptPath, timeout, notes, Packages: package, Process: process), null);
            default:
                return (null, new Refusal("failed", $"unknown_tool_kind: the manifest says kind '{tool.Kind}'"));
        }
    }

    /// <summary>
    /// The PowerShell the signed manifest entry's runtime asks for (backlog 2.10): Windows PowerShell 5.1 for winps (no runtime =
    /// winps), ITCC's PowerShell 7 for pwsh7 (SYSTEM only). Never the other one instead: a missing or incomplete PowerShell 7 is
    /// runtime_missing, an unknown runtime unknown_runtime.
    /// </summary>
    private (IProcessRunner? Runner, Refusal? Refusal) ProcessFor(ManifestTool tool)
    {
        switch (tool.Runtime)
        {
            case ToolRuntimes.WindowsPowerShell:
                return runner.Unavailable is { } why ? (null, new Refusal("failed", $"runner_unavailable: {why}")) : (runner, null);
            case ToolRuntimes.Pwsh7:
                if (tool.RunAs != "system")
                    return (null, new Refusal("failed", $"runtime_unsupported: runtime pwsh7 runs as SYSTEM only, the manifest says run_as {tool.RunAs} (the helper runs Windows PowerShell 5.1)"));
                if (pwsh7Runner is null) return (null, new Refusal("failed", "runtime_missing: this agent has no PowerShell 7 runner; it does not run a pwsh7 tool in Windows PowerShell"));
                if (pwsh7Runner.Unavailable is { } missing) return (null, new Refusal("failed", $"runtime_missing: {missing}"));
                return (pwsh7Runner, null);
            default:
                return (null, new Refusal("failed", $"unknown_runtime: the manifest says runtime '{tool.Runtime}'; this agent knows {ToolRuntimes.WindowsPowerShell} and {ToolRuntimes.Pwsh7}"));
        }
    }

    /// <summary>Runs a prepared tool and judges it: exit code, result line, output schema, verification.</summary>
    /// <param name="progress">Job progress a native tool posts while it runs (wu.download / wu.install); null = none.</param>
    public async Task<ToolExecution> ExecuteAsync(PreparedTool prepared, string label, CancellationToken ct, Func<int, string, Task>? progress = null)
    {
        var tool = prepared.Tool;
        if (tool.Kind == "native")
        {
            var started = DateTimeOffset.UtcNow;
            var native = await natives.RunAsync(tool.Name, prepared.Params, prepared.Timeout, ct, progress);
            var took = DateTimeOffset.UtcNow - started;
            if (native.Output is null) return new ToolExecution("failed", native.Error, null, null, null, "", "", took, false);
            // Ran and failed: the output (e.g. per-update results) goes with the error, capped like any output.
            if (native.Error is not null) return new ToolExecution("failed", native.Error, null, FitOutput(native.Output), null, "", "", took, false);
            var judged = Judge(prepared, null, native.Output, "", "", took, ranProcess: false);
            if (!native.ExitForUpdate) return judged;
            if (judged.Status == "succeeded") return judged with { ExitForUpdate = true };
            natives.CancelPendingUpdate();          // a result we cannot stand behind: no switch either
            return judged;
        }

        Directory.CreateDirectory(tmpDirectory);
        FolderAcl.RestrictToSystemAndAdmins(tmpDirectory);
        var runDir = Path.Combine(tmpDirectory, $"run-{label}-{Guid.NewGuid():N}");     // label = job id + attempt (plain) or "local"
        Directory.CreateDirectory(runDir);
        ProcessOutcome outcome;
        try
        {
            var paramsFile = Path.Combine(runDir, "params.json");
            // ToJsonString escapes every non-ASCII character as \uXXXX, so Windows PowerShell 5.1 reads the file correctly
            // whatever its code page (it reads a file without a byte-order mark as ANSI).
            AtomicFile.WriteAllBytes(paramsFile, ScriptProcess.Utf8NoBom.GetBytes(prepared.Params.ToJsonString()));
            outcome = await (prepared.Process ?? runner).RunAsync(new ProcessRequest(prepared.ScriptPath!, paramsFile, Path.GetDirectoryName(prepared.ScriptPath!)!, tmpDirectory, prepared.Timeout), ct);
        }
        finally
        {
            try { Directory.Delete(runDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        return JudgeProcess(prepared, outcome, prepared.Notes);
    }

    /// <summary>A finished process (SYSTEM or the helper's user step): start error, timeout, exit code, result line, then Judge.</summary>
    private ToolExecution JudgeProcess(PreparedTool prepared, ProcessOutcome outcome, IReadOnlyList<string> extraNotes)
    {
        var notes = new List<string>(extraNotes);
        if (outcome.StdoutTruncated) notes.Add($"stdout was longer than {CappedText.DefaultMaxChars / 1024} K characters; its middle was cut");
        if (outcome.StderrTruncated) notes.Add($"stderr was longer than {CappedText.DefaultMaxChars / 1024} K characters; its middle was cut");
        var stderr = notes.Count == 0 ? outcome.Stderr : outcome.Stderr + string.Concat(notes.Select(n => $"[itcc-agent: {n}]\n"));
        if (outcome.StartError is { } startError)
            return new ToolExecution("failed", $"{(prepared.OnPwsh7 ? "runtime_missing" : "runner_unavailable")}: {startError}", null, null, null, "", stderr, outcome.Duration, false);
        if (outcome.TimedOut)
            return new ToolExecution("failed", $"timeout: still running after {prepared.Timeout.TotalSeconds:0} s; the process tree was killed", null, null, null, outcome.Stdout, stderr, outcome.Duration, true);

        var parsed = ResultParser.Parse(outcome.Stdout);
        var exit = outcome.ExitCode ?? -1;
        // pwsh.exe that cannot start its .NET runtime (a damaged ITCC\pwsh folder) ends with a host error code before the script runs.
        if (prepared.OnPwsh7 && parsed.Output is null && Itcc.Shared.Tools.Pwsh7Runner.IsHostFailure(exit))
            return new ToolExecution("failed", $"runtime_missing: ITCC's PowerShell 7 could not start (.NET host exit 0x{unchecked((uint)exit):X8}); the script did not run",
                exit, null, null, outcome.Stdout, stderr, outcome.Duration, true);
        if (exit != 0)
        {
            var said = parsed.Output is { } o && Str(o["error"]) is { } code ? $": {code}" + (Str(o["message"]) is { } m ? $": {m}" : "") : "";
            return new ToolExecution("failed", $"exit_{exit}{said}", exit, FitOutput(parsed.Output), null, outcome.Stdout, stderr, outcome.Duration, true);
        }
        if (parsed.Output is null)
        {
            var cut = outcome.StdoutTruncated ? " (stdout was cut at 256 K characters)" : "";
            return new ToolExecution("failed", $"bad_result: {parsed.Error}{cut}", 0, null, null, outcome.Stdout, stderr, outcome.Duration, true);
        }
        return Judge(prepared, 0, parsed.Output, outcome.Stdout, stderr, outcome.Duration, ranProcess: true);
    }

    /// <summary>Runs a prepared tool as its manifest says: SYSTEM, the user through <paramref name="helper"/>, or both (SYSTEM first).</summary>
    private async Task<ToolExecution> RunPreparedAsync(PreparedTool prepared, IHelperChannel? helper, string label, CancellationToken ct,
        Func<int, string, Task>? progress = null)
    {
        switch (prepared.Tool.RunAs)
        {
            case "user":
                return helper is null
                    ? new ToolExecution("failed", "helper_unavailable: no helper to run the user part", null, null, null, "", "", TimeSpan.Zero, false)
                    : await ExecuteUserAsync(prepared, helper, label, ct);
            case "both":
                var system = await ExecuteAsync(prepared, label, ct, progress);
                if (system.Status != "succeeded") return system;
                if (helper is null) return CombineBoth(system, null, "nobody is signed in, so the per-user part did not run");
                var user = await ExecuteUserAsync(prepared, helper, label, ct);
                return CombineBoth(system, user, null);
            default:
                return await ExecuteAsync(prepared, label, ct, progress);
        }
    }

    /// <summary>
    /// The per-user part: the stored script (hashed again now, it must still be the signed manifest's) sent with the
    /// params plus itcc_phase = "user" to the helper, which runs it as the user; the answer is judged like a SYSTEM run.
    /// </summary>
    private async Task<ToolExecution> ExecuteUserAsync(PreparedTool prepared, IHelperChannel helper, string label, CancellationToken ct)
    {
        var tool = prepared.Tool;
        ToolExecution Failed(string error) => new("failed", error, null, null, null, "", "", TimeSpan.Zero, false);
        if (tool.Kind != "powershell" || prepared.ScriptPath is null) return Failed($"bad_run_as: only PowerShell tools run as the user (kind {tool.Kind})");
        var bytes = await File.ReadAllBytesAsync(prepared.ScriptPath, ct);
        if (Sha256.Hex(bytes) != tool.Sha256) return Failed("sha256_mismatch: the stored script changed before the user part could run");
        string script;
        try { script = StrictUtf8.GetString(bytes); }
        catch (System.Text.DecoderFallbackException) { return Failed("script_not_text: the script is not UTF-8 text, so it cannot be sent to the helper"); }
        var parameters = (JsonObject)prepared.Params.DeepClone();
        parameters["itcc_phase"] = "user";
        var stepId = HelperMessages.IsSafeId(label + "-user") ? label + "-user" : "step-" + Sha256.Hex(label)[..16];
        var who = $"{helper.Session.Username} (session {helper.Session.SessionId})";
        logger.LogInformation("Step {Step}: running {Tool} {Version} as {User} through the helper", stepId, tool.Name, tool.Version, who);
        var answer = await helper.RunUserStepAsync(new UserStepRequest(stepId, tool.Name, tool.Version, script, tool.Sha256!, parameters.ToJsonString(),
            (int)prepared.Timeout.TotalSeconds), ct);
        if (answer.Outcome is null) return Failed(answer.Error ?? "helper_error: no answer");
        return JudgeProcess(prepared, answer.Outcome, [$"ran as {who} through the ITCC helper"]);
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>run_as both: one result with each part's output under phases.system / phases.user; the user part decides the outcome.</summary>
    private ToolExecution CombineBoth(ToolExecution system, ToolExecution? user, string? skipped)
    {
        static bool PartOk(JsonObject? o) => o is not null && !(o["ok"] is JsonValue v && v.GetValueKind() == JsonValueKind.False);
        var output = new JsonObject
        {
            ["ok"] = PartOk(system.Output) && (user is null || (user.Status == "succeeded" && PartOk(user.Output))),
            ["phases"] = new JsonObject { ["system"] = system.Output?.DeepClone(), ["user"] = user?.Output?.DeepClone() },
        };
        if (skipped is not null) output["user_phase"] = $"skipped: {skipped}";
        var stdout = $"[itcc-agent: SYSTEM part]\n{system.Stdout}" + (user is null ? "" : $"\n[itcc-agent: user part]\n{user.Stdout}");
        var stderr = $"[itcc-agent: SYSTEM part]\n{system.Stderr}" + (user is null ? $"[itcc-agent: user part {skipped}]\n" : $"\n[itcc-agent: user part]\n{user.Stderr}");
        var took = system.Duration + (user?.Duration ?? TimeSpan.Zero);
        var fitted = FitOutput(output);
        if (user is not null && user.Status != "succeeded")
            return new ToolExecution("failed", $"user_phase: {user.Error}", user.ExitCode, fitted, null, stdout, stderr, took, true);
        if (fitted is null)
            return new ToolExecution("failed", $"bad_result: the output of both parts is larger than {_settings.MaxOutputBytes / 1024} KB", user?.ExitCode ?? system.ExitCode, null, null, stdout, stderr, took, true);
        return new ToolExecution("succeeded", null, user?.ExitCode ?? system.ExitCode, fitted, user?.Verify ?? system.Verify, stdout, stderr, took, true);
    }

    /// <summary>A run that ended normally with an output: size, output_schema, then the verification rule.</summary>
    private ToolExecution Judge(PreparedTool prepared, int? exit, JsonObject output, string stdout, string stderr, TimeSpan took, bool ranProcess)
    {
        if (FitOutput(output) is null)
            return new ToolExecution("failed", $"bad_result: the output is larger than {_settings.MaxOutputBytes / 1024} KB", exit, null, null, stdout, stderr, took, ranProcess);
        var shape = OutputValidator.Check(prepared.Tool.OutputSchema, output);
        if (!shape.Ok) return new ToolExecution("failed", $"output_schema: {shape.Summary()}", exit, output, null, stdout, stderr, took, ranProcess);
        JsonObject? verify = null;
        var rule = prepared.Verify is { } own ? own.Rule : prepared.Tool.Verify;
        if (!Verifier.ChecksNothing(rule))
        {
            var outcome = Verifier.Evaluate(rule, probes, new VerifyContext(prepared.Params, output, prepared.Tool.OutputSchema));
            // A job's own rule (a catalogue item's detection) says so in the detail; no mark = the signed manifest's rule.
            if (prepared.Verify is { } chosen) outcome = outcome with { Detail = $"{chosen.Label}: {outcome.Detail}" };
            verify = outcome.ToJson();
        }
        return new ToolExecution("succeeded", null, exit, output, verify, stdout, stderr, took, ranProcess);
    }

    private JsonObject? FitOutput(JsonObject? output) =>
        output is null || System.Text.Encoding.UTF8.GetByteCount(output.ToJsonString()) <= _settings.MaxOutputBytes ? output : null;

    // ---- the run-tool developer command ------------------------------------------------------------------------------

    /// <summary>
    /// Runs a tool from the local manifest and store without a job (itcc-agent run-tool): same checks, same run, same
    /// verification; nothing is journaled or sent. <paramref name="online"/> = the manifest may be refreshed and the script downloaded.
    /// </summary>
    public async Task<JsonObject> RunLocalAsync(string name, string version, JsonObject? parameters, bool online, CancellationToken ct)
    {
        IDisposable? place = null;
        try
        {
            var (prepared, refusal) = await PrepareAsync(name, version, null, null, parameters, canRefresh: online, allowDownload: online, ct);
            if (prepared is not null && prepared.Tool.RunAs == "user")
                (prepared, refusal) = (null, new Refusal("failed", "helper_needed: run-tool runs as this prompt's account; a per-user tool runs only as a job, through the ITCC helper"));
            if (prepared is not null && prepared.Tool.Kind == "native" && prepared.Tool.Name == NativeTools.AgentUpdate)
                (prepared, refusal) = (null, new Refusal("failed", "job_only: sys.agent_update runs only as a job (it ends the agent so ITCC Host can switch versions); see itcc-agent update-check"));
            if (prepared is not null) place = await _gate.EnterAsync(JobLanes.Of(prepared.Tool.Name, prepared.Tool.RunAs, prepared.Params), ct);
            if (prepared is { NeedsPackages: true }) (prepared, refusal) = await FetchPackagesAsync(prepared!, null, allowDownload: online, ct);
            if (prepared is null)
                return new JsonObject { ["tool"] = name, ["version"] = version, ["status"] = refusal?.Status ?? "failed", ["error"] = refusal?.Error, ["ran"] = false };
            if (prepared.Tool.RunAs == "both")
                prepared = prepared with { Notes = [.. prepared.Notes, "run_as both: run-tool runs only the SYSTEM part; the per-user part runs only in a job, through the ITCC helper"] };
            var run = await ExecuteAsync(prepared, "local", ct);
            return new JsonObject
            {
                ["tool"] = name,
                ["version"] = version,
                ["runner"] = prepared.Tool.Kind == "native" ? "native" : (prepared.Process ?? runner).Name,
                ["status"] = run.Status,
                ["error"] = run.Error,
                ["exit_code"] = run.ExitCode,
                ["output"] = run.Output?.DeepClone(),
                ["verify"] = run.Verify?.DeepClone(),
                ["duration_ms"] = (long)run.Duration.TotalMilliseconds,
                ["stdout"] = run.Stdout,
                ["stderr"] = run.Stderr,
            };
        }
        finally
        {
            place?.Dispose();
        }
    }

    // ---- talking to the server ---------------------------------------------------------------------------------------

    /// <summary>Accepted when the server took it, Dropped on 409 (lease lost), Kept otherwise (the job goes on).</summary>
    private async Task<ReportOutcome> PostProgressAsync(string id, int attempt, int percent, string message, CancellationToken ct, bool once = false)
    {
        try
        {
            var r = await api.PostJobProgressAsync(id, new JobProgressRequest { Attempt = attempt, Percent = percent, Message = message }, ct, once);
            if (r.IsSuccess) return ReportOutcome.Accepted;
            if (r.Status == 409) return ReportOutcome.Dropped;
            logger.LogWarning("Job {JobId}: progress not taken ({Status} {Code})", id, r.Status, r.Error?.Code);
            return ReportOutcome.Kept;
        }
        catch (ServerUnavailableException e)
        {
            logger.LogWarning("Job {JobId}: progress not sent ({Error}); running anyway", id, e.Message);
            return ReportOutcome.Unreachable;
        }
    }

    private async Task PostLogAsync(string id, int attempt, ToolExecution run, CancellationToken ct)
    {
        var (stdout, stderr, cut) = LogText.Fit(run.Stdout, run.Stderr);
        if (cut) logger.LogInformation("Job {JobId}: log cut to {Kb} KB for the server", id, LogText.MaxLogBytes / 1024);
        try
        {
            var r = await api.PostJobLogAsync(id, new JobLogRequest
            {
                Attempt = attempt, Stdout = stdout, Stderr = stderr, ExitCode = run.ExitCode, DurationMs = (long)run.Duration.TotalMilliseconds,
            }, ct);
            if (!r.IsSuccess) logger.LogWarning("Job {JobId}: log not taken ({Status} {Code})", id, r.Status, r.Error?.Code);
        }
        catch (ServerUnavailableException e)
        {
            logger.LogWarning("Job {JobId}: log not sent ({Error})", id, e.Message);
        }
    }

    /// <summary>Sends the journaled result until the server takes it or answers 409; when it stays unreachable, JobPoller sends it later.</summary>
    /// <param name="live">A secret-output tool's real result (the journal holds only its redacted copy); dropped when this returns.</param>
    private async Task ReportAsync(string id, CancellationToken ct, JobResultRequest? live = null)
    {
        for (var round = 1; round <= _settings.MaxReportRounds; round++)
        {
            var entry = journal.Get(id);
            if (entry is null || entry.Reported || entry.Result is null) return;
            var outcome = await Reporter.SendAsync(entry, ct, live);
            if (outcome != ReportOutcome.Unreachable) return;
            if (round < _settings.MaxReportRounds) await _delay(Backoff.Delay(round + 3, Random.Shared), ct);
        }
        logger.LogWarning("Job {JobId}: the server stayed unreachable; the result is kept in the journal and sent later", id);
    }

    private string Now() => clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? Limit(string? text) => text is null ? null : text.Length > 2000 ? text[..2000] : text;

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
