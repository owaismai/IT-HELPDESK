// The one place a tool process is started and watched: stdin closed at once, stdout/stderr read into CappedText buffers,
// a timeout that kills the whole process tree (Process.Kill(entireProcessTree: true)), and the same kill when the agent is
// stopping (then the job stays "started" in the journal and is reported interrupted after the restart).
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Itcc.Shared.Tools;

public static class ScriptProcess
{
    public static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(5);

    public static async Task<ProcessOutcome> RunAsync(ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct, int maxChars = CappedText.DefaultMaxChars)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        var watch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new ProcessOutcome { StartError = $"{psi.FileName} did not start", Duration = watch.Elapsed };
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return new ProcessOutcome { StartError = $"{psi.FileName} could not be started: {e.Message}", Duration = watch.Elapsed };
        }
        try { process.StandardInput.Close(); } catch (IOException) { }

        var stdout = new CappedText(maxChars);
        var stderr = new CappedText(maxChars);
        var pumps = Task.WhenAll(PumpAsync(process.StandardOutput, stdout), PumpAsync(process.StandardError, stderr));
        var timedOut = false;
        using (var limit = new CancellationTokenSource(timeout))
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token))
        {
            try
            {
                await process.WaitForExitAsync(either.Token);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                if (ct.IsCancellationRequested)
                {
                    await Task.WhenAny(pumps, Task.Delay(DrainWait, CancellationToken.None));
                    throw;
                }
                timedOut = true;
            }
        }
        if (timedOut) process.WaitForExit((int)DrainWait.TotalMilliseconds);
        await Task.WhenAny(pumps, Task.Delay(DrainWait, CancellationToken.None));   // a grandchild holding the pipe cannot hang the agent
        int? exit = null;
        if (!timedOut)
        {
            try { exit = process.ExitCode; } catch (InvalidOperationException) { }
        }
        return new ProcessOutcome
        {
            ExitCode = exit,
            TimedOut = timedOut,
            Stdout = stdout.ToString(),
            Stderr = stderr.ToString(),
            StdoutTruncated = stdout.Truncated,
            StderrTruncated = stderr.Truncated,
            Duration = watch.Elapsed,
        };
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // already gone, or nothing more this process may do about it
        }
    }

    private static async Task PumpAsync(StreamReader reader, CappedText into)
    {
        var buffer = new char[8192];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory())) > 0) into.Append(buffer.AsSpan(0, n));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // the pipe closed under us (process killed)
        }
    }

    /// <summary>UTF-8 without a byte-order mark (what PowerShell 7 writes, and what the agent writes params files in).</summary>
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
