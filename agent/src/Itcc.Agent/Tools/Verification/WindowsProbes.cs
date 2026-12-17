// The real verification probes on a Windows PC, read as the agent's account (SYSTEM): services (ServiceController),
// the registry in its 64-bit view (Microsoft.Win32.Registry), files and their version resources (FileVersionInfo), MSI
// product codes (the Uninstall keys, 64-bit and WOW6432Node), printers (WMI Win32_Printer), printer drivers
// (Win32_PrinterDriver, the same list Get-PrinterDriver shows) and winget packages (Get-WinGetPackage from the
// Microsoft.WinGet.Client module the installer lays down, run in ITCC's own PowerShell 7: as SYSTEM the module refuses Windows
// PowerShell 5.1, so since backlog 2.10 the check never runs there; no PowerShell 7 = "not evaluable", never a guess). HKCU read
// as SYSTEM would be SYSTEM's own hive, not the user's, so it is "not evaluable" until the helper exists (task 1.1).
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Inventory.Windows;
using Microsoft.Win32;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools.Verification;

[SupportedOSPlatform("windows")]
public sealed class WindowsProbes(string tempDirectory, IScriptCommandRunner pwsh7) : IVerificationProbes
{
    public static readonly TimeSpan WingetTimeout = TimeSpan.FromSeconds(90);
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    public Probe<string?> ServiceState(string service)
    {
        try
        {
            using var controller = new ServiceController(service);
            return Probe<string?>.Of(controller.Status.ToString());
        }
        catch (InvalidOperationException)
        {
            return Probe<string?>.Of(null);                     // no such service
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return Probe<string?>.NotEvaluable($"service {service} could not be read: {e.Message}");
        }
    }

    public Probe<RegistryRead> Registry(string hive, string path, string? valueName)
    {
        RegistryHive root;
        switch (hive)
        {
            case "HKLM": root = RegistryHive.LocalMachine; break;
            case "HKU": root = RegistryHive.Users; break;
            case "HKCR": root = RegistryHive.ClassesRoot; break;
            case "HKCU":
                if (WindowsIdentity.GetCurrent().IsSystem)
                    return Probe<RegistryRead>.NotEvaluable("HKCU read as SYSTEM is SYSTEM's own hive, not the user's (the per-user helper is task 1.1)");
                root = RegistryHive.CurrentUser;
                break;
            default: return Probe<RegistryRead>.NotEvaluable($"unknown hive {hive}");
        }
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(path);
            if (key is null) return Probe<RegistryRead>.Of(new RegistryRead(false, false, null));
            if (valueName is null) return Probe<RegistryRead>.Of(new RegistryRead(true, false, null));
            if (!key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase)) return Probe<RegistryRead>.Of(new RegistryRead(true, false, null));
            var value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            JsonNode? json = value switch
            {
                null => null,
                string s => JsonValue.Create(s),
                int i => JsonValue.Create((long)(uint)i),         // REG_DWORD is unsigned
                long l => JsonValue.Create(l),
                string[] list => new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                byte[] bytes => JsonValue.Create(Convert.ToHexStringLower(bytes)),
                _ => JsonValue.Create(value.ToString()),
            };
            return Probe<RegistryRead>.Of(new RegistryRead(true, true, json));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return Probe<RegistryRead>.NotEvaluable($@"{hive}\{path} could not be read: {e.Message}");
        }
    }

    public Probe<string> ExpandPath(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        if (expanded.Contains('%')) return Probe<string>.NotEvaluable($"unknown variable in {path}");
        if (!Path.IsPathFullyQualified(expanded)) return Probe<string>.NotEvaluable($"{expanded} is not a full path");
        return Probe<string>.Of(Path.GetFullPath(expanded));
    }

    public Probe<bool> FileExists(string fullPath)
    {
        try
        {
            return Probe<bool>.Of(File.Exists(fullPath));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return Probe<bool>.NotEvaluable($"{fullPath} could not be checked: {e.Message}");
        }
    }

    public Probe<FileVersionRead> FileVersion(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return Probe<FileVersionRead>.Of(new FileVersionRead(false, null));
            var info = FileVersionInfo.GetVersionInfo(fullPath);
            // The numeric parts are what Windows compares; the text form ("4.2 (beta)") is only a fallback.
            var numeric = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            var version = numeric != "0.0.0.0" ? numeric : string.IsNullOrWhiteSpace(info.FileVersion) ? null : info.FileVersion.Trim();
            return Probe<FileVersionRead>.Of(new FileVersionRead(true, version));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return Probe<FileVersionRead>.NotEvaluable($"{fullPath} could not be read: {e.Message}");
        }
    }

    public Probe<string?> MsiProduct(string productCode)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            foreach (var parent in new[] { Uninstall, Uninstall32 })
            {
                using var key = hklm.OpenSubKey($@"{parent}\{productCode}");
                if (key is not null) return Probe<string?>.Of($@"HKLM\{parent}\{productCode}");
            }
            return Probe<string?>.Of(null);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return Probe<string?>.NotEvaluable($"the Uninstall keys could not be read: {e.Message}");
        }
    }

    public Probe<bool> PrinterPresent(string name)
    {
        try
        {
            var printers = Wmi.Query(Wmi.Cimv2, "Win32_Printer", ["Name"]);
            return Probe<bool>.Of(printers.Any(p => p["name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
                && string.Equals(v.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception e) when (e is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return Probe<bool>.NotEvaluable($"Win32_Printer could not be read: {e.Message}");
        }
    }

    /// <summary>
    /// Win32_PrinterDriver names a driver "&lt;driver name&gt;,&lt;version&gt;,&lt;environment&gt;" (e.g. "HP Universal Printing PCL 6,3,Windows x64");
    /// the first part is the name Get-PrinterDriver shows, compared without regard to case.
    /// </summary>
    public Probe<bool> PrinterDriverPresent(string name)
    {
        try
        {
            var drivers = Wmi.Query(Wmi.Cimv2, "Win32_PrinterDriver", ["Name"]);
            return Probe<bool>.Of(drivers.Any(d => d["name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
                && string.Equals(PrinterDriverNames.NameOf(v.GetValue<string>()), name, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception e) when (e is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return Probe<bool>.NotEvaluable($"Win32_PrinterDriver could not be read: {e.Message}");
        }
    }

    /// <summary>
    /// The winget check, run by ITCC's PowerShell 7 (<see cref="WingetCheck.Command"/>): the module from &lt;ITCC&gt;\modules (the newest
    /// version there), Get-WinGetPackage -Id &lt;id&gt; -MatchOption Equals, the answer as one ITCC_RESULT line.
    /// </summary>
    public Probe<string?> WingetInstalledVersion(string id)
    {
        if (pwsh7.Unavailable is { } missing) return Probe<string?>.NotEvaluable($"runtime_missing: the winget check runs in ITCC's PowerShell 7: {missing}");
        var command = WingetCheck.Command(id);
        Directory.CreateDirectory(tempDirectory);
        var outcome = pwsh7.RunCommandAsync(command, tempDirectory, tempDirectory, WingetTimeout, CancellationToken.None).GetAwaiter().GetResult();
        return WingetCheck.Answer(outcome, WingetTimeout);
    }
}
