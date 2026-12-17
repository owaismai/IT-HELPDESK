// How the agent starts a tool script: one request in (script, params file, folders, timeout), one outcome out (exit code
// or timeout, capped stdout/stderr, how long it took). WindowsPowerShellRunner is the real one; Pwsh7Runner runs the same
// contract with ITCC's own PowerShell 7 for tools whose runtime is pwsh7 (backlog 2.10); PwshRunner with the developer's pwsh on
// a developer machine; tests use a fake. ProcessRunners.ForThisMachine / Pwsh7ForThisMachine pick one.
namespace Itcc.Shared.Tools;

public sealed record ProcessRequest(string ScriptPath, string ParamsFile, string WorkingDirectory, string TempDirectory, TimeSpan Timeout);

public sealed record ProcessOutcome
{
    /// <summary>The exit code, or null when the process timed out or could not be started.</summary>
    public int? ExitCode { get; init; }
    public bool TimedOut { get; init; }
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public bool StdoutTruncated { get; init; }
    public bool StderrTruncated { get; init; }
    public TimeSpan Duration { get; init; }
    /// <summary>Set when the process could not be started at all (then nothing ran).</summary>
    public string? StartError { get; init; }
}

public interface IProcessRunner
{
    string Name { get; }

    /// <summary>Null when the runner can start scripts here; otherwise why not.</summary>
    string? Unavailable { get; }

    /// <summary>Runs the script; kills the whole process tree on timeout. Cancelling <paramref name="ct"/> (agent stopping) kills it too and throws.</summary>
    Task<ProcessOutcome> RunAsync(ProcessRequest request, CancellationToken ct);
}

public static class ProcessRunners
{
    /// <summary>Windows PowerShell 5.1 on Windows (what the office PCs use); PowerShell 7 (pwsh) elsewhere, for developer runs.</summary>
    public static IProcessRunner ForThisMachine() => OperatingSystem.IsWindows() ? new WindowsPowerShellRunner() : new PwshRunner();

    /// <summary>
    /// The runner for runtime "pwsh7" tools (backlog 2.10): ITCC's own PowerShell 7 under <paramref name="programDir"/>\pwsh on
    /// Windows; elsewhere the developer's pwsh (it is PowerShell 7 too).
    /// </summary>
    public static IProcessRunner Pwsh7ForThisMachine(string programDir) => OperatingSystem.IsWindows() ? new Pwsh7Runner(programDir) : new PwshRunner();
}

/// <summary>The PowerShell a tool's signed manifest entry asks for (tool.json "runtime").</summary>
public static class ToolRuntimes
{
    /// <summary>Windows PowerShell 5.1 (powershell.exe): every tool that names no runtime.</summary>
    public const string WindowsPowerShell = "winps";
    /// <summary>ITCC's private PowerShell 7 (C:\Program Files\ITCC\pwsh\pwsh.exe).</summary>
    public const string Pwsh7 = "pwsh7";
}
