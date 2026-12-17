// Verification probes with a hand-filled PC, for tests (and nothing else): services, registry values, files with
// versions, MSI codes, printers, printer drivers, winget packages, and %Variables% for paths. Anything listed in NotEvaluable answers
// "not evaluable" so tests can check that such a rule never passes.
using System.Text.Json.Nodes;

namespace Itcc.Agent.Tools.Verification;

public sealed class FakeProbes : IVerificationProbes
{
    public Dictionary<string, string> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Key "HKLM\path" → value name → value ("" key = the key exists with no values).</summary>
    public Dictionary<string, Dictionary<string, JsonNode?>> RegistryKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Full path → version (null = a file with no version resource).</summary>
    public Dictionary<string, string?> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MsiCodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Printers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PrinterDrivers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Winget { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ProgramFiles"] = @"C:\Program Files",
        ["ProgramFiles(x86)"] = @"C:\Program Files (x86)",
        ["SystemRoot"] = @"C:\Windows",
    };
    /// <summary>Probe names that answer "not evaluable": service, registry, path, file, msi, printer, printer_driver, winget.</summary>
    public HashSet<string> NotEvaluable { get; } = new(StringComparer.Ordinal);

    public void SetRegistry(string hive, string path, string? valueName, JsonNode? value)
    {
        var key = $@"{hive}\{path}";
        if (!RegistryKeys.TryGetValue(key, out var values)) RegistryKeys[key] = values = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        if (valueName is not null) values[valueName] = value;
    }

    private Probe<T>? Blocked<T>(string probe) => NotEvaluable.Contains(probe) ? Probe<T>.NotEvaluable($"fake probe {probe} is not evaluable") : null;

    public Probe<string?> ServiceState(string service) =>
        Blocked<string?>("service") ?? Probe<string?>.Of(Services.TryGetValue(service, out var state) ? state : null);

    public Probe<RegistryRead> Registry(string hive, string path, string? valueName)
    {
        if (Blocked<RegistryRead>("registry") is { } b) return b;
        if (!RegistryKeys.TryGetValue($@"{hive}\{path}", out var values)) return Probe<RegistryRead>.Of(new RegistryRead(false, false, null));
        if (valueName is null) return Probe<RegistryRead>.Of(new RegistryRead(true, false, null));
        return Probe<RegistryRead>.Of(values.TryGetValue(valueName, out var v) ? new RegistryRead(true, true, v?.DeepClone()) : new RegistryRead(true, false, null));
    }

    public Probe<string> ExpandPath(string path)
    {
        if (Blocked<string>("path") is { } b) return b;
        var expanded = System.Text.RegularExpressions.Regex.Replace(path, "%([^%]+)%", m => Variables.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
        if (expanded.Contains('%')) return Probe<string>.NotEvaluable($"unknown variable in {path}");
        return expanded.Length > 2 && expanded[1] == ':' && expanded[2] == '\\' ? Probe<string>.Of(expanded) : Probe<string>.NotEvaluable($"{expanded} is not a full path");
    }

    public Probe<bool> FileExists(string fullPath) => Blocked<bool>("file") ?? Probe<bool>.Of(Files.ContainsKey(fullPath));

    public Probe<FileVersionRead> FileVersion(string fullPath) =>
        Blocked<FileVersionRead>("file") ?? Probe<FileVersionRead>.Of(Files.TryGetValue(fullPath, out var v) ? new FileVersionRead(true, v) : new FileVersionRead(false, null));

    public Probe<string?> MsiProduct(string productCode) =>
        Blocked<string?>("msi") ?? Probe<string?>.Of(MsiCodes.Contains(productCode) ? $@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{productCode}" : null);

    public Probe<bool> PrinterPresent(string name) => Blocked<bool>("printer") ?? Probe<bool>.Of(Printers.Contains(name));

    public Probe<bool> PrinterDriverPresent(string name) => Blocked<bool>("printer_driver") ?? Probe<bool>.Of(PrinterDrivers.Contains(name));

    public Probe<string?> WingetInstalledVersion(string id) =>
        Blocked<string?>("winget") ?? Probe<string?>.Of(Winget.TryGetValue(id, out var v) ? v : null);
}
