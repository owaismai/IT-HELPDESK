// One job as the agent's journal remembers it (journal/<job_id>.json): leased -> started -> finished | interrupted, plus
// whether its result has reached the server. The journal is what lets a reboot mid-job be reported honestly.
using Itcc.Shared.Protocol;

namespace Itcc.Shared.Journal;

public static class JournalStates
{
    public const string Leased = "leased";
    public const string Started = "started";
    public const string Finished = "finished";
    public const string Interrupted = "interrupted";

    /// <summary>The allowed moves. leased -> finished is used when the agent refuses a job without running it (v0).</summary>
    public static bool CanMove(string from, string to) => (from, to) switch
    {
        (Leased, Started) or (Leased, Finished) or (Leased, Interrupted) => true,
        (Started, Finished) or (Started, Interrupted) => true,
        _ => false,
    };

    public static bool IsTerminal(string state) => state is Finished or Interrupted;
}

public sealed class JournalEntry
{
    public string JobId { get; set; } = "";
    public int Attempt { get; set; } = 1;
    public string? ToolName { get; set; }
    public string State { get; set; } = JournalStates.Leased;
    public string? LeasedAt { get; set; }
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    /// <summary>The result to send to the server (set when finished or interrupted).</summary>
    public JobResultRequest? Result { get; set; }
    public bool Reported { get; set; }
    public string? ReportedAt { get; set; }
    public int ReportAttempts { get; set; }
    public string? LastReportError { get; set; }
}
