// What a verification rule may look at on the PC (planning/07 10.1 detection rules): a service's state, a registry key
// or value, a file and its version, an MSI product code, a printer, a printer driver, a winget package. Each probe answers with evidence or
// says it could not look ("not evaluable" and why); it never guesses. WindowsProbes reads the real PC, FakeProbes is for
// tests, UnavailableProbes is what a non-Windows machine has.
using System.Text.Json.Nodes;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools.Verification;

/// <summary>A probe's answer: Evaluable with a Value (which may itself mean "absent"), or not evaluable and Why.</summary>
public readonly record struct Probe<T>(bool Evaluable, T Value, string? Why)
{
    public static Probe<T> Of(T value) => new(true, value, null);
    public static Probe<T> NotEvaluable(string why) => new(false, default!, why);
}

/// <summary>Registry read: whether the key and the value exist, and the value as JSON (text, number, list of text, hex for binary).</summary>
public sealed record RegistryRead(bool KeyExists, bool ValueExists, JsonNode? Value);

/// <summary>Whether the file exists and its version ("10.0.26100.1"), null when it has no version resource.</summary>
public sealed record FileVersionRead(bool Exists, string? Version);

public interface IVerificationProbes
{
    /// <summary>The service's state ("Running", "Stopped", "StartPending", ...); Value null = no such service.</summary>
    Probe<string?> ServiceState(string service);

    /// <param name="hive">HKLM, HKU, HKCR or HKCU (already normalised).</param>
    Probe<RegistryRead> Registry(string hive, string path, string? valueName);

    /// <summary>The path with %Variables% expanded; not evaluable when a variable is unknown or the result is not a full path.</summary>
    Probe<string> ExpandPath(string path);

    Probe<bool> FileExists(string fullPath);

    Probe<FileVersionRead> FileVersion(string fullPath);

    /// <summary>The Uninstall key where the MSI product code was found, or null when it is not installed.</summary>
    Probe<string?> MsiProduct(string productCode);

    Probe<bool> PrinterPresent(string name);

    /// <summary>Whether a printer driver of this name (as Get-PrinterDriver shows it) is installed, for any environment.</summary>
    Probe<bool> PrinterDriverPresent(string name);

    /// <summary>The installed version of a winget package, "" when installed with no version, null when not installed.</summary>
    Probe<string?> WingetInstalledVersion(string id);
}

/// <summary>A machine that is not Windows: every probe is "not evaluable" (the agent never claims what it did not see).</summary>
public sealed class UnavailableProbes : IVerificationProbes
{
    private readonly string _why = $"verification probes read Windows only (this system is {Environment.OSVersion.Platform})";

    public Probe<string?> ServiceState(string service) => Probe<string?>.NotEvaluable(_why);
    public Probe<RegistryRead> Registry(string hive, string path, string? valueName) => Probe<RegistryRead>.NotEvaluable(_why);
    public Probe<string> ExpandPath(string path) => Probe<string>.NotEvaluable(_why);
    public Probe<bool> FileExists(string fullPath) => Probe<bool>.NotEvaluable(_why);
    public Probe<FileVersionRead> FileVersion(string fullPath) => Probe<FileVersionRead>.NotEvaluable(_why);
    public Probe<string?> MsiProduct(string productCode) => Probe<string?>.NotEvaluable(_why);
    public Probe<bool> PrinterPresent(string name) => Probe<bool>.NotEvaluable(_why);
    public Probe<bool> PrinterDriverPresent(string name) => Probe<bool>.NotEvaluable(_why);
    public Probe<string?> WingetInstalledVersion(string id) => Probe<string?>.NotEvaluable(_why);
}

public static class VerificationProbes
{
    /// <param name="tempDirectory">TEMP for the winget check's PowerShell (the agent's tmp folder).</param>
    /// <param name="programDir">The ITCC program folder: the winget check runs in its PowerShell 7 (pwsh\) with its modules\ (backlog 2.10).</param>
    public static IVerificationProbes ForThisMachine(string tempDirectory, string programDir) =>
        OperatingSystem.IsWindows() ? new WindowsProbes(tempDirectory, new Pwsh7Runner(programDir)) : new UnavailableProbes();
}

/// <summary>Win32_PrinterDriver's Name is "&lt;driver&gt;,&lt;version&gt;,&lt;environment&gt;"; the driver part is what Get-PrinterDriver shows.</summary>
public static class PrinterDriverNames
{
    /// <summary>"HP Universal Printing PCL 6,3,Windows x64" → "HP Universal Printing PCL 6" (a name may itself hold commas: only the last two parts go).</summary>
    public static string NameOf(string wmiName)
    {
        var parts = wmiName.Split(',');
        return parts.Length >= 3 ? string.Join(',', parts[..^2]) : wmiName;
    }
}
