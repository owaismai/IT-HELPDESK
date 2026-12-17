// For developer machines and the Linux tests only: runs a tool script with PowerShell 7 (pwsh) using the same arguments
// and contract as the Windows runner. pwsh is looked for on PATH, then as a .NET global tool (~/.dotnet/tools/pwsh). It
// keeps the developer's environment (pwsh needs it to start) but points TEMP/TMP/TMPDIR at the agent's tmp folder.
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Itcc.Shared.Tools;

public sealed class PwshRunner(string? executable = null) : IProcessRunner
{
    private readonly string? _exe = executable ?? Find();

    public string Name => "PowerShell 7 (pwsh, developer runs only)";

    public string? Executable => _exe;

    public string? Unavailable => _exe is null ? "pwsh was not found on PATH or in ~/.dotnet/tools" : null;

    /// <summary>The pwsh executable, or null when there is none.</summary>
    public static string? Find()
    {
        var name = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", name);
        return File.Exists(tool) ? tool : null;
    }

    public Task<ProcessOutcome> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        if (_exe is null) return Task.FromResult(new ProcessOutcome { StartError = Unavailable });
        var psi = new ProcessStartInfo(_exe)
        {
            WorkingDirectory = request.WorkingDirectory,
            StandardOutputEncoding = ScriptProcess.Utf8NoBom,
            StandardErrorEncoding = ScriptProcess.Utf8NoBom,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", request.ScriptPath, "-ParamsFile", request.ParamsFile })
            psi.ArgumentList.Add(arg);
        psi.Environment["TEMP"] = request.TempDirectory;
        psi.Environment["TMP"] = request.TempDirectory;
        psi.Environment["TMPDIR"] = request.TempDirectory;
        // A .NET global tool's launcher needs to find the runtime; give it the one this process runs on.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")))
        {
            var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
            if (File.Exists(Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")))
            {
                psi.Environment["DOTNET_ROOT"] = root;
                psi.Environment["PATH"] = root + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
            }
        }
        return ScriptProcess.RunAsync(psi, request.Timeout, ct);
    }
}
