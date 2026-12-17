// Runs a tool the way planning/06 9.2 and itcc/tools/README.md say: %SystemRoot%\System32\WindowsPowerShell\v1.0\
// powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File run.ps1 -ParamsFile params.json, as the agent's
// account (SYSTEM), in the tool's folder, with an explicit environment: PATH = the Windows system folders only, PSModulePath
// = the machine module folders only, TEMP/TMP = the agent's tmp folder, plus the plain Windows variables PowerShell needs.
// ForUser() is the same runner for itcc-helper.exe (a user step, in the signed-in user's own process): it also passes the
// user's home/logon variables through and TEMP/TMP stay the user's own temp folder (the request's TempDirectory).
// Windows PowerShell writes redirected output in the console's OEM code page, so that is how it is read.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Itcc.Shared.Tools;

public sealed partial class WindowsPowerShellRunner(IReadOnlyList<string>? extraPassedThrough = null) : IProcessRunner, IScriptCommandRunner
{
    /// <summary>Extra variables a user step gets from the helper's (the user's) environment: home folder, logon server, OneDrive.</summary>
    public static readonly IReadOnlyList<string> UserPassedThrough =
    [
        "HOMEDRIVE", "HOMEPATH", "HOMESHARE", "LOGONSERVER", "USERDNSDOMAIN", "USERDOMAIN_ROAMINGPROFILE", "SESSIONNAME", "CLIENTNAME",
        "OneDrive", "OneDriveCommercial",
    ];

    /// <summary>The runner itcc-helper.exe uses for user steps.</summary>
    public static WindowsPowerShellRunner ForUser() => new(UserPassedThrough);

    /// <summary>Windows variables passed through from the agent's own (service) environment; nothing else is inherited.</summary>
    public static readonly IReadOnlyList<string> PassedThrough =
    [
        "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT", "OS", "COMPUTERNAME", "USERNAME", "USERDOMAIN", "USERPROFILE",
        "APPDATA", "LOCALAPPDATA", "ProgramData", "ALLUSERSPROFILE", "PUBLIC", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
        "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "DriverData",
    ];

    public string Name => extraPassedThrough is null ? "Windows PowerShell 5.1" : "Windows PowerShell 5.1 (as the signed-in user)";

    public static string SystemRoot =>
        Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } root ? root : Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static string PowerShellExe => Path.Combine(SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    public string? Unavailable =>
        !OperatingSystem.IsWindows() ? "Windows PowerShell runs only on Windows"
        : !File.Exists(PowerShellExe) ? $"{PowerShellExe} is missing"
        : null;

    /// <summary>The environment every tool gets (see the file comment). Public so tests and the README can show it.</summary>
    public static Dictionary<string, string> ToolEnvironment(string tempDirectory, Func<string, string?>? read = null, IReadOnlyList<string>? extra = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in extra is null ? PassedThrough : PassedThrough.Concat(extra))
        {
            if (read(name) is { Length: > 0 } value) env[name] = value;
        }
        var root = read("SystemRoot") is { Length: > 0 } r ? r : SystemRoot;
        var programFiles = read("ProgramFiles") is { Length: > 0 } pf ? pf : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        env["SystemRoot"] = root;
        env["PATH"] = $@"{root}\System32;{root};{root}\System32\WindowsPowerShell\v1.0";
        env["PSModulePath"] = $@"{programFiles}\WindowsPowerShell\Modules;{root}\System32\WindowsPowerShell\v1.0\Modules";
        env["TEMP"] = tempDirectory;
        env["TMP"] = tempDirectory;
        return env;
    }

    public Task<ProcessOutcome> RunAsync(ProcessRequest request, CancellationToken ct)
    {
        if (Unavailable is { } why) return Task.FromResult(new ProcessOutcome { StartError = why });
        var psi = NewStartInfo(request.WorkingDirectory, request.TempDirectory);
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", request.ScriptPath, "-ParamsFile", request.ParamsFile })
            psi.ArgumentList.Add(arg);
        return ScriptProcess.RunAsync(psi, request.Timeout, ct);
    }

    /// <summary>Runs a fixed command (the agent's own, e.g. the winget check of a verify rule) with the same environment.</summary>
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
        var psi = new ProcessStartInfo(PowerShellExe) { WorkingDirectory = workingDirectory };
        psi.Environment.Clear();
        foreach (var (name, value) in ToolEnvironment(tempDirectory, extra: extraPassedThrough)) psi.Environment[name] = value;
        var console = ConsoleEncoding();
        psi.StandardOutputEncoding = console;
        psi.StandardErrorEncoding = console;
        return psi;
    }

    /// <summary>How a PowerShell started with a hidden console writes redirected output: the OEM code page on Windows (UTF-8 elsewhere).</summary>
    public static Encoding ConsoleEncoding() => OperatingSystem.IsWindows() ? OemEncoding() : Encoding.UTF8;

    [SupportedOSPlatform("windows")]
    private static Encoding OemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();
}
