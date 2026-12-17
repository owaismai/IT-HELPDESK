// Registry reads the Windows collectors share: the Windows version keys (CurrentBuild, UBR, DisplayVersion) and the
// three "a reboot is pending" markers (component servicing, Windows Update, pending file renames).
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Itcc.Agent.Inventory.Windows;

[SupportedOSPlatform("windows")]
internal static class WindowsRegistry
{
    public const string CurrentVersionPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static RegistryKey LocalMachine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    public static string? ReadString(RegistryKey key, string name) => key.GetValue(name) switch
    {
        string s when s.Trim().Length > 0 => s.Trim(),
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    public static long? ReadNumber(RegistryKey key, string name) => key.GetValue(name) switch
    {
        int i => (uint)i,             // REG_DWORD comes back signed; it is an unsigned 32-bit value
        long l => l,
        string s when long.TryParse(s, out var n) => n,
        _ => null,
    };

    /// <summary>"26100.6584" style build (CurrentBuild.UBR), or null when not readable.</summary>
    public static string? Build()
    {
        using var hklm = LocalMachine();
        using var cv = hklm.OpenSubKey(CurrentVersionPath);
        if (cv is null) return null;
        var build = ReadString(cv, "CurrentBuild") ?? ReadString(cv, "CurrentBuildNumber");
        var ubr = ReadNumber(cv, "UBR");
        return build is null ? null : ubr is null ? build : $"{build}.{ubr}";
    }

    public static JsonObject VersionKeys()
    {
        using var hklm = LocalMachine();
        using var cv = hklm.OpenSubKey(CurrentVersionPath);
        var o = new JsonObject();
        if (cv is null) return NotMeasured.Because($"HKLM\\{CurrentVersionPath} is missing");
        foreach (var name in new[] { "ProductName", "EditionID", "DisplayVersion", "ReleaseId", "CurrentBuild", "InstallationType" })
            o[System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name)] = ReadString(cv, name);
        o["ubr"] = ReadNumber(cv, "UBR");
        o["build"] = Build();
        return o;
    }

    /// <summary>Whether Windows is waiting for a reboot, and which marker says so.</summary>
    public static (bool Pending, List<string> Reasons) PendingReboot()
    {
        var reasons = new List<string>();
        using var hklm = LocalMachine();
        using (var cbs = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
            if (cbs is not null) reasons.Add("component_based_servicing");
        using (var wu = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            if (wu is not null) reasons.Add("windows_update");
        using (var sm = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            if (sm?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }) reasons.Add("pending_file_rename");
        return (reasons.Count > 0, reasons);
    }
}
