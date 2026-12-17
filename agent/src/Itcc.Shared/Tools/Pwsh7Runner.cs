// Runs a tool whose signed manifest entry says runtime "pwsh7" (backlog 2.10): ITCC's private PowerShell 7, which the MSI and
// install.ps1 lay down in C:\Program Files\ITCC\pwsh\ (the official portable win-x64 zip, version and sha256 pinned in
// installer/modules/VERSIONS.json), with the Microsoft.WinGet.Client module ITCC ships for it in C:\Program Files\ITCC\modules\.
// Why: as SYSTEM the WinGet module refuses Windows PowerShell 5.1 ("This cmdlet is not supported in Windows PowerShell"); in
// PowerShell 7 it works (CI run 38071507886). Same contract as WindowsPowerShellRunner: pwsh.exe -NoProfile -NonInteractive
// -ExecutionPolicy Bypass -File run.ps1 -ParamsFile params.json as the agent's account (SYSTEM), in the tool's folder, the same explicit
// environment (Windows variables passed through, PATH = the Windows system folders, TEMP/TMP = the agent's tmp folder) with
// PSModulePath = ITCC's module folder only (PowerShell 7 adds its own $PSHOME\Modules), telemetry and update checks off, the same
// timeout, kill and output caps (ScriptProcess). It never falls back to Windows PowerShell or to another pwsh on the PC: when its own
// pwsh is missing or incomplete, Unavailable says why and the job fails runtime_missing.
using System.Diagnostics;
using System.Text;

namespace Itcc.Shared.Tools;

public sealed class Pwsh7Runner(string programDir) : IProcessRunner, IScriptCommandRunner
{
    /// <summary>The folder under the ITCC program folder that holds PowerShell 7 ($PSHOME).</summary>
    public const string RuntimeFolder = "pwsh";
    /// <summary>The folder under the ITCC program folder that holds the modules ITCC ships for PowerShell 7.</summary>
    public const string ModulesFolder = "modules";
    /// <summary>The files a usable PowerShell 7 folder must have (the launcher, the app it starts and the engine).</summary>
    public static readonly IReadOnlyList<string> RequiredFiles = ["pwsh.exe", "pwsh.dll", "System.Management.Automation.dll", "hostfxr.dll"];

    public string Name => "PowerShell 7 (ITCC's own, runtime pwsh7)";

    public string ProgramDir => programDir;
    public string Home => Path.Combine(programDir, RuntimeFolder);
    public string Executable => Path.Combine(Home, "pwsh.exe");
    public string ModulePath => Path.Combine(programDir, ModulesFolder);

    public string? Unavailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return "ITCC's PowerShell 7 runs only on Windows";
            var missing = RequiredFiles.Where(f => !File.Exists(Path.Combine(Home, f))).ToList();
            if (missing.Count == RequiredFiles.Count) return $"ITCC's PowerShell 7 is not installed ({Home} has no pwsh.exe): install or repair the ITCC agent (MSI)";
            if (missing.Count > 0) return $"ITCC's PowerShell 7 in {Home} is incomplete (missing {string.Join(", ", missing)}): repair the ITCC agent (MSI)";
            return null;
        }
    }

    /// <summary>
    /// The environment every pwsh7 tool gets: WindowsPowerShellRunner's (Windows variables, system PATH, TEMP/TMP), with
    /// PSModulePath = ITCC's module folder and PowerShell 7's telemetry and update check switched off.
    /// </summary>
    public static Dictionary<string, string> ToolEnvironment(string programDir, string tempDirectory, Func<string, string?>? read = null)
    {
        var env = WindowsPowerShellRunner.ToolEnvironment(tempDirectory, read);
        var root = env["SystemRoot"];
        env["PATH"] = $@"{Path.Combine(programDir, RuntimeFolder)};{root}\System32;{root};{root}\System32\WindowsPowerShell\v1.0";
        env["PSModulePath"] = Path.Combine(programDir, ModulesFolder);
        env["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        env["POWERSHELL_UPDATECHECK"] = "Off";
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return env;
    }

    /// <summary>
    /// True for an exit code the .NET host (hostfxr / apphost) returns when pwsh.exe could not start its runtime at all
    /// (0x80008080..0x800080FF, e.g. 0x80008083 "the application's runtime could not be found"): ITCC's PowerShell 7 is broken,
    /// the script never ran.
    /// </summary>
    public static bool IsHostFailure(int exitCode) => unchecked((uint)exitCode) is >= 0x80008080u and <= 0x800080FFu;

    public Task<ProcessOutcome> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        if (Unavailable is { } why) return Task.FromResult(new ProcessOutcome { StartError = why });
        var psi = NewStartInfo(request.WorkingDirectory, request.TempDirectory);
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", request.ScriptPath, "-ParamsFile", request.ParamsFile })
            psi.ArgumentList.Add(arg);
        return ScriptProcess.RunAsync(psi, request.Timeout, ct);
    }

    /// <summary>Runs a fixed command of the agent's own (the winget_installed check of a verify rule) with the same environment.</summary>
    public Task<ProcessOutcome> RunCommandAsync(string command, string workingDirectory, string tempDirectory, TimeSpan timeout, CancellationToken ct)
    {
        if (Unavailable is { } why) return Task.FromResult(new ProcessOutcome { StartError = why });
        var psi = NewStartInfo(workingDirectory, tempDirectory);
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) })
            psi.ArgumentList.Add(arg);
        return ScriptProcess.RunAsync(psi, timeout, ct);
    }

    private ProcessStartInfo NewStartInfo(string workingDirectory, string tempDirectory)
    {
        var psi = new ProcessStartInfo(Executable) { WorkingDirectory = workingDirectory };
        psi.Environment.Clear();
        foreach (var (name, value) in ToolEnvironment(programDir, tempDirectory)) psi.Environment[name] = value;
        // PowerShell 7 writes redirected output in the console's code page like Windows PowerShell; read it the same way.
        var console = WindowsPowerShellRunner.ConsoleEncoding();
        psi.StandardOutputEncoding = console;
        psi.StandardErrorEncoding = console;
        return psi;
    }
}

/// <summary>A runner that can also run a fixed command of the agent's own (verification probes).</summary>
public interface IScriptCommandRunner
{
    string? Unavailable { get; }
    Task<ProcessOutcome> RunCommandAsync(string command, string workingDirectory, string tempDirectory, TimeSpan timeout, CancellationToken ct);
}
