// The job journal on disk: one JSON file per job in journal\, each change written atomically (temp file + rename), so a
// crash never loses or half-writes a state. On start-up RecoverInterrupted() turns jobs cut off by a crash into
// "interrupted" results to report (planning/03_ARCHITECTURE.md 5.3).
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Itcc.Shared.Protocol;

namespace Itcc.Shared.Journal;

public interface IJobJournal
{
    JournalEntry? Get(string jobId);
    IReadOnlyList<JournalEntry> All();
    /// <summary>Records a job the server handed over. Returns the existing entry (unchanged) if this attempt is already known.</summary>
    (JournalEntry Entry, bool IsNew) Lease(string jobId, int attempt, string? toolName);
    JournalEntry MarkStarted(string jobId);
    JournalEntry Finish(string jobId, JobResultRequest result);
    JournalEntry Interrupt(string jobId, string reason);
    JournalEntry MarkReported(string jobId);
    JournalEntry RecordReportFailure(string jobId, string error);
    IReadOnlyList<JournalEntry> Unreported();
    IReadOnlyList<JournalEntry> RecoverInterrupted();
    int PruneReported(TimeSpan olderThan);
}

public sealed partial class JsonFileJournal : IJobJournal
{
    public const string InterruptedError = "The agent stopped (crash, reboot or update) before this job finished.";
    private readonly string _dir;
    private readonly IClock _clock;
    private readonly object _gate = new();

    public JsonFileJournal(string directory, IClock? clock = null)
    {
        _dir = directory;
        _clock = clock ?? SystemClock.Instance;
        Directory.CreateDirectory(_dir);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SafeId();

    /// <summary>Job ids become file names, so only plain ids are accepted (no path separators, no dots).</summary>
    public static bool IsSafeJobId(string jobId) => SafeId().IsMatch(jobId);

    private string FileOf(string jobId)
    {
        if (!IsSafeJobId(jobId)) throw new ArgumentException($"job id '{jobId}' is not a plain id", nameof(jobId));
        return Path.Combine(_dir, jobId + ".json");
    }

    private string Now() => _clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public JournalEntry? Get(string jobId)
    {
        lock (_gate) return Read(FileOf(jobId));
    }

    public IReadOnlyList<JournalEntry> All()
    {
        lock (_gate)
        {
            var list = new List<JournalEntry>();
            foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
            {
                if (Path.GetFileName(file).StartsWith('.')) continue;
                var entry = Read(file);
                if (entry is not null) list.Add(entry);
            }
            return list.OrderBy(e => e.LeasedAt, StringComparer.Ordinal).ThenBy(e => e.JobId, StringComparer.Ordinal).ToList();
        }
    }

    public (JournalEntry Entry, bool IsNew) Lease(string jobId, int attempt, string? toolName)
    {
        lock (_gate)
        {
            var existing = Read(FileOf(jobId));
            if (existing is not null && existing.Attempt >= attempt) return (existing, false);
            var entry = new JournalEntry { JobId = jobId, Attempt = attempt, ToolName = toolName, State = JournalStates.Leased, LeasedAt = Now() };
            Write(entry);
            return (entry, true);
        }
    }

    public JournalEntry MarkStarted(string jobId) => Move(jobId, JournalStates.Started, e => e.StartedAt = Now());

    public JournalEntry Finish(string jobId, JobResultRequest result) => Move(jobId, JournalStates.Finished, e =>
    {
        e.FinishedAt = Now();
        e.Result = result;
    });

    public JournalEntry Interrupt(string jobId, string reason) => Move(jobId, JournalStates.Interrupted, e =>
    {
        e.FinishedAt = Now();
        e.Result = new JobResultRequest
        {
            Attempt = e.Attempt,
            Status = "interrupted",
            Error = reason,
            StartedAt = e.StartedAt,   // null = the job never started (the server may then retry it safely)
            FinishedAt = e.FinishedAt,
        };
    });

    public JournalEntry MarkReported(string jobId) => Change(jobId, e =>
    {
        if (!JournalStates.IsTerminal(e.State)) throw new InvalidOperationException($"job {jobId} is {e.State}; only a finished or interrupted job can be reported");
        e.Reported = true;
        e.ReportedAt = Now();
        e.LastReportError = null;
    });

    public JournalEntry RecordReportFailure(string jobId, string error) => Change(jobId, e =>
    {
        e.ReportAttempts++;
        e.LastReportError = error.Length > 500 ? error[..500] : error;
    });

    public IReadOnlyList<JournalEntry> Unreported() =>
        All().Where(e => JournalStates.IsTerminal(e.State) && !e.Reported).ToList();

    public IReadOnlyList<JournalEntry> RecoverInterrupted()
    {
        lock (_gate)
        {
            var recovered = new List<JournalEntry>();
            foreach (var entry in All().Where(e => !JournalStates.IsTerminal(e.State)))
            {
                recovered.Add(Interrupt(entry.JobId, InterruptedError));
            }
            return recovered;
        }
    }

    public int PruneReported(TimeSpan olderThan)
    {
        lock (_gate)
        {
            var cutoff = _clock.UtcNow - olderThan;
            var removed = 0;
            foreach (var entry in All().Where(e => e.Reported))
            {
                if (DateTimeOffset.TryParse(entry.ReportedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at < cutoff)
                {
                    File.Delete(FileOf(entry.JobId));
                    removed++;
                }
            }
            return removed;
        }
    }

    private JournalEntry Move(string jobId, string to, Action<JournalEntry> fill) => Change(jobId, e =>
    {
        if (!JournalStates.CanMove(e.State, to)) throw new InvalidOperationException($"job {jobId} cannot go from {e.State} to {to}");
        e.State = to;
        fill(e);
    });

    private JournalEntry Change(string jobId, Action<JournalEntry> change)
    {
        lock (_gate)
        {
            var entry = Read(FileOf(jobId)) ?? throw new KeyNotFoundException($"job {jobId} is not in the journal");
            change(entry);
            Write(entry);
            return entry;
        }
    }

    private void Write(JournalEntry entry) =>
        AtomicFile.WriteAllText(FileOf(entry.JobId), JsonSerializer.Serialize(entry, StateJson.Default.JournalEntry));

    /// <summary>A file that cannot be read is moved aside (".corrupt") so it is kept for a technician but never blocks the agent.</summary>
    private static JournalEntry? Read(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(file), StateJson.Default.JournalEntry);
        }
        catch (JsonException)
        {
            File.Move(file, file + ".corrupt", overwrite: true);
            return null;
        }
    }
}
