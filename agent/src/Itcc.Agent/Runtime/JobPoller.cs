// Asks the server for work (long poll GET /agent/v1/jobs/next?wait=25&slots=N). A job is written to the journal as leased and
// handed to the ToolRunner, which runs it and reports the result. Since 16 Dec 2026 the poller asks again while jobs run, as long
// as fewer than the runner's MaxParallelJobs run (the server leases only what may run beside them, by the same lanes: JobLanes);
// with all places taken it waits for one to end. PollOnceAsync (tests, one poll) still waits for the job it got. On start-up jobs a crash cut off are reported as interrupted, and results the server has not taken yet are
// sent again (also every 5 minutes, and at the first answered poll after the server could not be reached).
using Itcc.Agent.Api;
using Itcc.Agent.Tools;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Journal;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed class JobPoller(ApiClient api, IJobJournal journal, SettingsStore settings, ToolRunner runner, IClock clock, ILogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public static readonly TimeSpan ResendEvery = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan KeepReported = TimeSpan.FromDays(30);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private DateTimeOffset? _lastFlush;
    private bool _lastOfferRan;

    /// <summary>Start-up: jobs left leased/started by a crash become interrupted; then every unsent result is sent.</summary>
    public async Task<IReadOnlyList<JournalEntry>> RecoverAsync(CancellationToken ct)
    {
        var recovered = journal.RecoverInterrupted();
        foreach (var e in recovered) logger.LogWarning("Job {JobId} (attempt {Attempt}) was cut off by a restart; reporting it as interrupted", e.JobId, e.Attempt);
        await FlushAsync(ct);
        journal.PruneReported(KeepReported);
        return recovered;
    }

    /// <summary>Sends every finished or interrupted result the server has not taken yet. Returns how many it took (409 counts: dropped for good).</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        _lastFlush = clock.UtcNow;
        var taken = 0;
        foreach (var entry in journal.Unreported())
        {
            if (entry.Result is null) continue;
            var outcome = await runner.Reporter.SendAsync(entry, ct);
            if (outcome is ReportOutcome.Accepted or ReportOutcome.Dropped) taken++;
        }
        return taken;
    }

    /// <summary>One long poll. Returns the job the server offered (already run and answered) or null.</summary>
    public async Task<JobOffer?> PollOnceAsync(CancellationToken ct)
    {
        var (offer, run) = await PollAndStartAsync(ct);
        if (run is not null) await run;
        return offer;
    }

    /// <summary>One long poll; a new job is started and its run handed back (null when there was none, or it is not new).</summary>
    private async Task<(JobOffer? Offer, Task? Run)> PollAndStartAsync(CancellationToken ct)
    {
        _lastOfferRan = false;
        if (runner.ExitRequested) return (null, null);  // a self-update is switching: take no more work
        var offer = await api.NextJobAsync(settings.Snapshot().PollWaitS, ct, runner.MaxParallelJobs);
        // The server answered: a result it could not be reached for goes out now, before its lease runs out on the server,
        // instead of at the next 5-minute resend (ITCC e2e E2E-9: server stopped during a job and started again).
        if (runner.Reporter.ServerWasUnreachable)
        {
            logger.LogInformation("The server answers again; sending the results it could not be reached for");
            await FlushAsync(ct);
        }
        if (offer is null) return (null, null);
        var run = Start(offer, ct);
        _lastOfferRan = run is not null;
        return (offer, run);
    }

    /// <summary>The run of a new job (it reports itself), or null when the job is not new or not acceptable.</summary>
    private Task? Start(JobOffer offer, CancellationToken ct)
    {
        if (!JsonFileJournal.IsSafeJobId(offer.Id))
        {
            logger.LogError("Ignored a job with an id that is not a plain id ({Id})", offer.Id.Length > 80 ? offer.Id[..80] : offer.Id);
            return null;
        }
        var attempt = offer.Attempt ?? 1;
        var (entry, isNew) = journal.Lease(offer.Id, attempt, offer.Tool?.Name ?? offer.ToolName ?? offer.ToolId);
        if (!isNew)
        {
            logger.LogDebug("Job {JobId} attempt {Attempt} is already in the journal ({State}); not handled again", offer.Id, attempt, entry.State);
            return null;
        }
        logger.LogInformation("Job {JobId} attempt {Attempt} ({Tool}) received", offer.Id, attempt, offer.Tool?.Name ?? offer.ToolName ?? offer.ToolId ?? "?");
        // On the thread pool: preparing a tool (hashing, a download) must not hold up the next poll.
        return Task.Run(() => runner.RunJobAsync(offer, attempt, ct), CancellationToken.None);
    }

    /// <summary>Runs until cancelled or the PC is retired. Only an approved (active) PC asks for work.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await RecoverAsync(ct);
        var refusals = 0;
        var running = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            Reap(running);
            if (runner.ExitRequested)
            {
                await Task.Delay(Timeout.Infinite, ct);      // the agent is ending for a self-update
                return;
            }
            if (running.Count >= runner.MaxParallelJobs)
            {
                // Every place is taken: wait for a job to end before asking for more.
                await Task.WhenAny(Task.WhenAny(running), Task.Delay(Timeout.Infinite, ct));
                continue;
            }
            var s = settings.Snapshot();
            if (s.DeviceStatus != DeviceStatuses.Active)
            {
                await _delay(TimeSpan.FromSeconds(15), ct);
                continue;
            }
            var began = clock.UtcNow;
            try
            {
                var (_, run) = await PollAndStartAsync(ct);
                if (run is not null) running.Add(run);
                refusals = 0;
            }
            catch (ApiException e) when (e is not DeviceRetiredException)
            {
                refusals++;
                var wait = Backoff.Delay(refusals + 3, Random.Shared);
                logger.LogWarning("Asking for work refused: {Error}. Trying again in {Seconds:0} s", e.Message, wait.TotalSeconds);
                await _delay(wait, ct);
                continue;
            }
            if (_lastFlush is null || clock.UtcNow - _lastFlush.Value >= ResendEvery) await FlushAsync(ct);
            // After a job, ask again at once (more may be queued). A server that answers "nothing" at once (no long poll)
            // is asked at most once per poll_wait_s.
            if (_lastOfferRan) continue;
            var elapsed = clock.UtcNow - began;
            var minimum = TimeSpan.FromSeconds(s.PollWaitS);
            if (elapsed < minimum) await _delay(minimum - elapsed, ct);
        }
    }

    /// <summary>Drops the runs that ended. A retired PC ends the poller (as before); any other fault was logged by the runner.</summary>
    private void Reap(List<Task> running)
    {
        for (var i = running.Count - 1; i >= 0; i--)
        {
            var t = running[i];
            if (!t.IsCompleted) continue;
            running.RemoveAt(i);
            if (t.Exception?.InnerException is DeviceRetiredException retired) throw retired;
            if (t.IsFaulted) logger.LogError(t.Exception!.InnerException, "A job run ended with an error");
        }
    }
}
