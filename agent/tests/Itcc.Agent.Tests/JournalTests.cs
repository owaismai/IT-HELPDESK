// The job journal: allowed state moves, atomic one-file-per-job storage, and recovery after a crash (a new journal over
// the same folder turns leased/started jobs into interrupted results to report).
using Itcc.Shared;
using Itcc.Shared.Journal;
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Tests;

public class JournalTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Leased_started_finished_then_reported()
    {
        using var dir = new TempDir();
        var j = new JsonFileJournal(dir.Path, new ManualClock(T0));
        var (entry, isNew) = j.Lease("41", 1, "fix.spooler_reset");
        Assert.True(isNew);
        Assert.Equal(JournalStates.Leased, entry.State);
        Assert.Equal(JournalStates.Started, j.MarkStarted("41").State);
        var done = j.Finish("41", new JobResultRequest { Attempt = 1, Status = "succeeded" });
        Assert.Equal(JournalStates.Finished, done.State);
        Assert.Single(j.Unreported());
        j.MarkReported("41");
        Assert.Empty(j.Unreported());
        Assert.True(File.Exists(Path.Combine(dir.Path, "41.json")));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void Illegal_moves_are_refused()
    {
        using var dir = new TempDir();
        var j = new JsonFileJournal(dir.Path);
        j.Lease("1", 1, null);
        j.Finish("1", new JobResultRequest { Attempt = 1, Status = "failed" });
        Assert.Throws<InvalidOperationException>(() => j.MarkStarted("1"));
        Assert.Throws<InvalidOperationException>(() => j.Interrupt("1", "x"));
        j.Lease("2", 1, null);
        Assert.Throws<InvalidOperationException>(() => j.MarkReported("2"));      // not finished yet
        Assert.Throws<KeyNotFoundException>(() => j.MarkStarted("3"));
        Assert.True(JournalStates.CanMove(JournalStates.Leased, JournalStates.Finished));
        Assert.False(JournalStates.CanMove(JournalStates.Finished, JournalStates.Started));
    }

    [Fact]
    public void Same_attempt_is_not_leased_twice_but_a_new_attempt_is()
    {
        using var dir = new TempDir();
        var j = new JsonFileJournal(dir.Path);
        Assert.True(j.Lease("9", 1, "t").IsNew);
        Assert.False(j.Lease("9", 1, "t").IsNew);
        var (again, isNew) = j.Lease("9", 2, "t");
        Assert.True(isNew);
        Assert.Equal(2, again.Attempt);
    }

    [Fact]
    public void Recovery_after_a_crash_reports_interrupted()
    {
        using var dir = new TempDir();
        var before = new JsonFileJournal(dir.Path, new ManualClock(T0));
        before.Lease("100", 1, "a");
        before.MarkStarted("100");
        before.Lease("101", 1, "b");                       // leased, never started
        before.Lease("102", 1, "c");
        before.Finish("102", new JobResultRequest { Attempt = 1, Status = "succeeded" });
        // "crash": the process is gone; a new journal opens the same folder.
        var after = new JsonFileJournal(dir.Path, new ManualClock(T0.AddMinutes(3)));
        var recovered = after.RecoverInterrupted();
        Assert.Equal(["100", "101"], recovered.Select(e => e.JobId).Order().ToArray());
        var started = after.Get("100")!;
        Assert.Equal(JournalStates.Interrupted, started.State);
        Assert.Equal("interrupted", started.Result!.Status);
        Assert.NotNull(started.Result.StartedAt);
        Assert.Null(after.Get("101")!.Result!.StartedAt);   // never started: safe to retry
        Assert.Equal(3, after.Unreported().Count);
        Assert.Empty(after.RecoverInterrupted());          // a second start-up finds nothing more
    }

    [Fact]
    public void Unsafe_job_ids_are_refused_and_corrupt_files_moved_aside()
    {
        using var dir = new TempDir();
        var j = new JsonFileJournal(dir.Path);
        Assert.Throws<ArgumentException>(() => j.Lease("../x", 1, null));
        Assert.Throws<ArgumentException>(() => j.Lease("a.b", 1, null));
        Assert.False(JsonFileJournal.IsSafeJobId(""));
        Assert.True(JsonFileJournal.IsSafeJobId("01J9ZK7Q1X2Y3Z"));
        File.WriteAllText(Path.Combine(dir.Path, "5.json"), "{ not json");
        Assert.Empty(j.All());
        Assert.True(File.Exists(Path.Combine(dir.Path, "5.json.corrupt")));
    }

    [Fact]
    public void Old_reported_entries_are_pruned()
    {
        using var dir = new TempDir();
        var clock = new ManualClock(T0);
        var j = new JsonFileJournal(dir.Path, clock);
        j.Lease("1", 1, null);
        j.Finish("1", new JobResultRequest { Attempt = 1, Status = "failed" });
        j.MarkReported("1");
        clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, j.PruneReported(TimeSpan.FromDays(30)));
        Assert.Empty(j.All());
    }
}
