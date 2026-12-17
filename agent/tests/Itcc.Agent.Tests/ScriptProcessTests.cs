// ScriptProcess with real child processes (cmd.exe on Windows, /bin/sh elsewhere): a tool process counts as finished when it
// exits, even when a grandchild it left behind still holds the stdout/stderr pipes open (Windows: a console child such as
// conhost or a `start /b` program inherits them), with the output read up to then; and stdin is closed at once, so a child
// that reads its input to the end (as Windows PowerShell does when stdin is redirected) is not left waiting for it.
using System.Diagnostics;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

[Collection(RealProcessCollection.Name)]                // timed real processes: not next to the parallel tests
public class ScriptProcessTests
{
    private static ProcessStartInfo Shell(string windows, string unix)
    {
        if (OperatingSystem.IsWindows())
            return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { Arguments = $"/d /c \"{windows}\"" };
        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(unix);
        return psi;
    }

    [Fact]
    public async Task A_process_that_exits_is_finished_even_when_a_grandchild_still_holds_its_pipes()
    {
        // The grandchild (ping / sleep) lives about 20 s and keeps the pipes open; the process itself exits at once with 3.
        var psi = Shell("echo before& echo on-stderr 1>&2& start /b ping -n 20 127.0.0.1& exit 3",
            "echo before; echo on-stderr >&2; sleep 20 & exit 3");
        var watch = Stopwatch.StartNew();
        var outcome = await ScriptProcess.RunAsync(psi, TimeSpan.FromSeconds(120), CancellationToken.None);
        var took = watch.Elapsed;
        Assert.Null(outcome.StartError);
        Assert.False(outcome.TimedOut, $"reported as timed out after {took}");
        Assert.Equal(3, outcome.ExitCode);
        Assert.Contains("before", outcome.Stdout);
        Assert.Contains("on-stderr", outcome.Stderr);
        // Exit seen at once, then at most DrainWait for the pipes: far less than the grandchild's 20 s.
        Assert.True(took < ScriptProcess.DrainWait + TimeSpan.FromSeconds(8), $"took {took}: the exit was not seen while the grandchild held the pipes");
    }

    [Fact]
    public async Task A_process_that_reads_stdin_to_the_end_is_not_left_waiting_for_input()
    {
        var psi = Shell("findstr x& echo done", "cat; echo done");
        var outcome = await ScriptProcess.RunAsync(psi, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.False(outcome.TimedOut, "the child waited for stdin: it was not closed");
        Assert.Contains("done", outcome.Stdout);
    }
}
