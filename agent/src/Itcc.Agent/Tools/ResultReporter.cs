// Sends one journaled result to the server and records the answer in the journal: accepted (also a duplicate of what the
// server already has) = reported; 409 (lease_lost or already_reported) = the server has moved on, so it is dropped and
// never sent again; anything else = kept and sent again later (JobPoller.FlushAsync every 5 minutes, and at start-up). A result
// kept because the server could not be reached at all is sent again as soon as the server answers the next job poll
// (ServerWasUnreachable; JobPoller.PollOnceAsync), not at the 5-minute resend: by then the job's lease may have run out on the
// server and the result would be refused (lease_lost) and the job run again (ITCC e2e E2E-9, server down during a job).
using Itcc.Agent.Api;
using Itcc.Shared.Journal;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Tools;

/// <summary>Accepted / Dropped (409): done. Kept: the server refused it for now. Unreachable: no answer (worth retrying soon).</summary>
public enum ReportOutcome { Accepted, Dropped, Kept, Unreachable }

public sealed class ResultReporter(ApiClient api, IJobJournal journal, ILogger logger)
{
    private volatile bool _serverWasUnreachable;

    /// <summary>True after a send got no answer from the server at all (network error or repeated 5xx); false again after any answer.</summary>
    public bool ServerWasUnreachable => _serverWasUnreachable;

    /// <param name="live">The result to post instead of the journal's (a secret-output tool: the journal keeps only a redacted copy).</param>
    public async Task<ReportOutcome> SendAsync(JournalEntry entry, CancellationToken ct, Itcc.Shared.Protocol.JobResultRequest? live = null)
    {
        if (entry.Result is null) return ReportOutcome.Kept;
        ApiResult r;
        try
        {
            r = await api.PostJobResultAsync(entry.JobId, live ?? entry.Result, ct);
        }
        catch (ServerUnavailableException e)
        {
            journal.RecordReportFailure(entry.JobId, e.Message);
            _serverWasUnreachable = true;
            logger.LogWarning("Result of job {JobId} ({Status}) not delivered, the server is unreachable: {Error}; sent again as soon as it answers", entry.JobId, entry.Result.Status, e.Message);
            return ReportOutcome.Unreachable;
        }
        _serverWasUnreachable = false;
        if (r.IsSuccess)
        {
            journal.MarkReported(entry.JobId);
            logger.LogInformation("Result of job {JobId} ({Status}) accepted", entry.JobId, entry.Result.Status);
            return ReportOutcome.Accepted;
        }
        if (r.Status == 409)
        {
            journal.MarkReported(entry.JobId);
            logger.LogWarning("Result of job {JobId} ({Status}) dropped: the server answered 409 {Code} (it has moved the job on)", entry.JobId, entry.Result.Status, r.Error?.Code);
            return ReportOutcome.Dropped;
        }
        var why = r.Status == 404 ? "the server has no result route for it (404)" : $"{r.Status} {r.Error?.Code} {r.Error?.Message}".TrimEnd();
        journal.RecordReportFailure(entry.JobId, why);
        logger.LogWarning("Result of job {JobId} not taken: {Why}; kept and sent again later", entry.JobId, why);
        return ReportOutcome.Kept;
    }
}
