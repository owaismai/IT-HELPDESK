// The ten inventory sections read on a real Windows PC (planning/06_AGENT.md 9.3): WMI classes and registry keys only,
// never Win32_Product (it triggers MSI repairs). Each part that cannot be read is reported as "not measured".
// Values that change every minute (battery charge, uptime) are left to the heartbeat so a section's hash stays stable.
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Itcc.Agent.Inventory.Windows;

[SupportedOSPlatform("windows")]
public static class WindowsCollectors
{
    /// <param name="updates">The updates section (Windows Update search in the background); null = a new one with its own search cache.</param>
    /// <param name="waitForUpdateSearch">The `itcc-agent inventory` command: wait for the update search (capped) instead of reporting it as running.</param>
    public static IReadOnlyList<IInventoryCollector> All(Updates.UpdatesInventory? updates = null, bool waitForUpdateSearch = false) =>
    [
        new WindowsCollector("os", Os),
        new WindowsCollector("hardware", Hardware),
        new WindowsCollector("disks", Disks),
        new WindowsCollector("network", Network),
        new WindowsCollector("apps", Apps),
        new WindowsCollector("services", Services),
        new Updates.UpdatesCollector(updates ?? NewUpdatesInventory(), waitForUpdateSearch),
        new WindowsCollector("security", Security),
        new WindowsCollector("printers", Printers),
        new WindowsCollector("users", Users),
    ];

    /// <summary>The services every PC reports (planning/06_AGENT.md 9.3), in this order.</summary>
    public static readonly string[] WatchedServices =
        ["Spooler", "wuauserv", "BITS", "WinDefend", "Dnscache", "LanmanWorkstation", "ClickToRunSvc", "W32Time", "Winmgmt", "EventLog", "mpssvc"];

    private sealed class WindowsCollector(string section, Func<JsonObject?> read) : IInventoryCollector
    {
        public string Section { get; } = section;
        public JsonObject? Collect(CancellationToken ct) => read();
    }

    // ---- os ------------------------------------------------------------------------------------------------------------
    internal static JsonObject Os()
    {
        var o = new JsonObject
        {
            ["windows"] = Wmi.Try(() => Wmi.First(Wmi.Cimv2, "Win32_OperatingSystem",
                ["Caption", "Version", "BuildNumber", "OSArchitecture", "InstallDate", "LastBootUpTime", "ProductType", "OSLanguage"]), "Win32_OperatingSystem"),
            ["registry"] = Wmi.Try(WindowsRegistry.VersionKeys, "CurrentVersion registry key"),
            ["pending_reboot"] = Wmi.Try(() =>
            {
                var (pending, reasons) = WindowsRegistry.PendingReboot();
                return new JsonObject { ["pending"] = pending, ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode?)r).ToArray()) };
            }, "pending reboot keys"),
            ["activation"] = NotMeasured.Because("licence/activation state (SoftwareLicensingProduct) is not read in agent v0"),
        };
        return o;
    }

    // ---- hardware ------------------------------------------------------------------------------------------------------
    internal static JsonObject Hardware() => new()
    {
        ["computer_system"] = Wmi.Try(() => Wmi.First(Wmi.Cimv2, "Win32_ComputerSystem",
            ["Manufacturer", "Model", "SystemType", "TotalPhysicalMemory", "NumberOfProcessors", "NumberOfLogicalProcessors", "Domain", "PartOfDomain", "PCSystemType"]), "Win32_ComputerSystem"),
        ["product"] = Wmi.Try(() => Wmi.First(Wmi.Cimv2, "Win32_ComputerSystemProduct", ["Vendor", "Name", "Version", "IdentifyingNumber", "UUID"]), "Win32_ComputerSystemProduct"),
        ["bios"] = Wmi.Try(() => Wmi.First(Wmi.Cimv2, "Win32_BIOS", ["Manufacturer", "SMBIOSBIOSVersion", "SerialNumber", "ReleaseDate"]), "Win32_BIOS"),
        ["processors"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_Processor",
            ["Name", "Manufacturer", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed"])), "Win32_Processor"),
        ["memory_modules"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_PhysicalMemory",
            ["Capacity", "Speed", "Manufacturer", "PartNumber", "DeviceLocator"])), "Win32_PhysicalMemory"),
        // Battery charge is in the heartbeat; here only what the battery is (an empty list = no battery found).
        ["batteries"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_Battery", ["DeviceID", "Name", "Chemistry", "DesignVoltage"])), "Win32_Battery"),
    };

    // ---- disks ---------------------------------------------------------------------------------------------------------
    internal static JsonObject Disks() => new()
    {
        ["drives"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_DiskDrive",
            ["Index", "Model", "Size", "InterfaceType", "MediaType", "SerialNumber", "Status", "Partitions"])), "Win32_DiskDrive"),
        ["volumes"] = Wmi.Try(() =>
        {
            var rows = Wmi.Query(Wmi.Cimv2, "Win32_LogicalDisk", ["DeviceID", "FileSystem", "Size", "FreeSpace", "VolumeName"], "DriveType = 3");
            foreach (var row in rows)
            {
                // Free space in GB with one decimal: exact bytes would change the section's hash at every collection.
                var free = row["free_space"]?.GetValue<long>();
                row.Remove("free_space");
                row["free_gb"] = free is null ? null : Math.Round(free.Value / 1e9, 1);
            }
            return Wmi.Array(rows);
        }, "Win32_LogicalDisk"),
    };

    // ---- network -------------------------------------------------------------------------------------------------------
    internal static JsonObject Network() => new()
    {
        ["adapters"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_NetworkAdapterConfiguration",
            ["InterfaceIndex", "Description", "MACAddress", "IPAddress", "IPSubnet", "DefaultIPGateway", "DNSServerSearchOrder", "DNSDomain", "DHCPEnabled", "DHCPServer"],
            "IPEnabled = TRUE")), "Win32_NetworkAdapterConfiguration"),
        ["wifi"] = NotMeasured.Because("Wi-Fi network name (netsh wlan) is not read in agent v0"),
    };

    // ---- apps (registry Uninstall keys; never Win32_Product) -----------------------------------------------------------
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Uninstall32Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly Regex UserSid = new(@"^S-1-(5-21|12-1)-[0-9-]+$", RegexOptions.CultureInvariant);

    internal static JsonObject Apps()
    {
        var apps = new List<JsonObject>();
        var skipped = 0;
        var sources = new JsonArray();
        using (var hklm = WindowsRegistry.LocalMachine())
        {
            skipped += ReadUninstall(hklm, UninstallPath, "machine", "x64", null, apps, sources);
            skipped += ReadUninstall(hklm, Uninstall32Path, "machine", "x86", null, apps, sources);
        }
        using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
        {
            // Only the hives of users whose profile is loaded now (logged on); others are not opened.
            foreach (var sid in users.GetSubKeyNames().Where(n => UserSid.IsMatch(n)))
            {
                using var hive = users.OpenSubKey(sid);
                if (hive is not null) skipped += ReadUninstall(hive, UninstallPath.Replace("SOFTWARE", "Software", StringComparison.Ordinal), "user", null, sid, apps, sources);
            }
        }
        var sorted = apps.OrderBy(a => (string?)a["name"], StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => (string?)a["version"], StringComparer.Ordinal)
            .ThenBy(a => (string?)a["key"], StringComparer.Ordinal).ToList();
        return new JsonObject
        {
            ["apps"] = Wmi.Array(sorted),
            ["count"] = sorted.Count,
            ["skipped_system_components"] = skipped,
            ["sources"] = sources,
            ["store_apps"] = NotMeasured.Because("Store (Appx) apps are not listed in agent v0"),
        };
    }

    private static int ReadUninstall(RegistryKey root, string path, string scope, string? arch, string? sid, List<JsonObject> into, JsonArray sources)
    {
        using var key = root.OpenSubKey(path);
        if (key is null) return 0;
        sources.Add(sid is null ? $"HKLM\\{path}" : $"HKU\\{sid}\\{path}");
        var skipped = 0;
        foreach (var name in key.GetSubKeyNames())
        {
            using var app = key.OpenSubKey(name);
            if (app is null) continue;
            var displayName = WindowsRegistry.ReadString(app, "DisplayName");
            if (displayName is null) continue;
            // System components and patches (they have a parent) are not apps a person installed.
            if (WindowsRegistry.ReadNumber(app, "SystemComponent") == 1 || WindowsRegistry.ReadString(app, "ParentKeyName") is not null) { skipped++; continue; }
            into.Add(new JsonObject
            {
                ["name"] = displayName,
                ["version"] = WindowsRegistry.ReadString(app, "DisplayVersion"),
                ["publisher"] = WindowsRegistry.ReadString(app, "Publisher"),
                ["install_date"] = WindowsRegistry.ReadString(app, "InstallDate"),
                ["scope"] = scope,
                ["arch"] = arch,
                ["sid"] = sid,
                ["windows_installer"] = WindowsRegistry.ReadNumber(app, "WindowsInstaller") == 1,
                ["key"] = name,
            });
        }
        return skipped;
    }

    // ---- services ------------------------------------------------------------------------------------------------------
    internal static JsonObject Services()
    {
        var where = string.Join(" OR ", WatchedServices.Select(s => $"Name = '{s}'"));
        var node = Wmi.Try(() =>
        {
            var found = Wmi.Query(Wmi.Cimv2, "Win32_Service", ["Name", "DisplayName", "State", "StartMode", "Status"], where)
                .ToDictionary(r => (string?)r["name"] ?? "", StringComparer.OrdinalIgnoreCase);
            return Wmi.Array(WatchedServices.Select(s => found.TryGetValue(s, out var row)
                ? (JsonObject)row.DeepClone().AsObject().Also(r => r["present"] = true)
                : new JsonObject { ["name"] = s, ["present"] = false }));
        }, "Win32_Service");
        return new JsonObject { ["services"] = node };
    }

    // ---- updates (Updates/UpdatesInventory.cs: WUA search, reboot flags, last search / install) ---------------------------
    /// <summary>Installed hotfixes (Win32_QuickFixEngineering), sorted by id.</summary>
    public static JsonNode? Hotfixes() => Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_QuickFixEngineering", ["HotFixID", "Description", "InstalledOn"])
        .OrderBy(r => (string?)r["hot_fix_id"], StringComparer.Ordinal)), "Win32_QuickFixEngineering");

    private static Updates.UpdatesInventory NewUpdatesInventory() =>
        new(new Updates.UpdateSearchCache(new Updates.WindowsUpdateAgent(), Shared.SystemClock.Instance, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance), Hotfixes);

    // ---- security ------------------------------------------------------------------------------------------------------
    internal static JsonObject Security() => new()
    {
        ["tpm"] = Wmi.Try(() => (JsonNode?)Wmi.First(Wmi.Tpm, "Win32_Tpm",
            ["IsEnabled_InitialValue", "IsActivated_InitialValue", "IsOwned_InitialValue", "SpecVersion", "ManufacturerIdTxt", "ManufacturerVersion"])
            ?? new JsonObject { ["present"] = false }, "Win32_Tpm"),
        ["defender"] = Wmi.Try(() => (JsonNode?)Wmi.First(Wmi.Defender, "MSFT_MpComputerStatus",
            ["AMServiceEnabled", "AntivirusEnabled", "AntispywareEnabled", "RealTimeProtectionEnabled", "BehaviorMonitorEnabled", "IsTamperProtected",
             "AMProductVersion", "AntivirusSignatureVersion", "AntivirusSignatureLastUpdated"])
            ?? NotMeasured.Because("MSFT_MpComputerStatus returned nothing"), "MSFT_MpComputerStatus"),
        ["bitlocker"] = Wmi.Try(() =>
        {
            var rows = Wmi.Query(Wmi.BitLocker, "Win32_EncryptableVolume", ["DriveLetter", "ProtectionStatus", "VolumeType", "EncryptionMethod"]);
            foreach (var row in rows)
            {
                row["protection"] = row["protection_status"]?.GetValue<long>() switch { 0 => "off", 1 => "on", 2 => "unknown", _ => null };
            }
            return Wmi.Array(rows.OrderBy(r => (string?)r["drive_letter"], StringComparer.Ordinal));
        }, "Win32_EncryptableVolume"),
        ["local_admins"] = NotMeasured.Because("local Administrators group membership is not read in agent v0"),
    };

    // ---- printers ------------------------------------------------------------------------------------------------------
    internal static JsonObject Printers() => new()
    {
        // The agent runs as SYSTEM, so "default" here is SYSTEM's default printer, not the user's (that comes with the helper).
        ["printers"] = Wmi.Try(() => Wmi.Array(Wmi.Query(Wmi.Cimv2, "Win32_Printer",
            ["Name", "DriverName", "PortName", "Default", "Network", "Local", "Shared", "WorkOffline", "PrinterStatus", "Location"])
            .OrderBy(r => (string?)r["name"], StringComparer.OrdinalIgnoreCase)), "Win32_Printer"),
        ["spooler"] = Wmi.Try(() => Wmi.First(Wmi.Cimv2, "Win32_Service", ["State", "StartMode"], "Name = 'Spooler'"), "Spooler service"),
    };

    // ---- users ---------------------------------------------------------------------------------------------------------
    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>
    /// The Windows profiles (ProfileList) and who is logged on now (WTS). Returns null when the profile list itself cannot
    /// be read, so the server is never told that every profile has gone.
    /// </summary>
    internal static JsonObject? Users()
    {
        var users = new List<JsonObject>();
        try
        {
            using var hklm = WindowsRegistry.LocalMachine();
            using var list = hklm.OpenSubKey(ProfileListPath);
            if (list is null) return null;
            foreach (var sid in list.GetSubKeyNames().Where(n => UserSid.IsMatch(n)))
            {
                using var profile = list.OpenSubKey(sid);
                if (profile is null) continue;
                users.Add(new JsonObject
                {
                    ["sid"] = sid,
                    ["username"] = WtsSessions.NameOf(sid),
                    ["profile_path"] = WindowsRegistry.ReadString(profile, "ProfileImagePath"),
                    ["last_logon"] = ProfileLoadTime(profile),
                    ["is_admin"] = null,           // not measured in v0 (needs local group membership)
                });
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
        return new JsonObject
        {
            ["users"] = Wmi.Array(users.OrderBy(u => (string?)u["sid"], StringComparer.Ordinal)),
            ["sessions"] = Wmi.Try(() => Wmi.Array(WtsSessions.UserSessions().OrderBy(s => s.SessionId).Select(s => new JsonObject
            {
                ["session"] = s.SessionId, ["state"] = s.State, ["username"] = s.FullName, ["sid"] = s.Sid,
            })), "WTSEnumerateSessions"),
        };
    }

    /// <summary>When the profile was last loaded (LocalProfileLoadTimeHigh/Low, Windows 10+), as UTC ISO; null if absent.</summary>
    private static string? ProfileLoadTime(RegistryKey profile)
    {
        var high = WindowsRegistry.ReadNumber(profile, "LocalProfileLoadTimeHigh");
        var low = WindowsRegistry.ReadNumber(profile, "LocalProfileLoadTimeLow");
        if (high is null || low is null) return null;
        var fileTime = (high.Value << 32) | (low.Value & 0xFFFFFFFF);
        if (fileTime <= 0) return null;
        try { return Wmi.Iso(DateTime.FromFileTimeUtc(fileTime)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

internal static class JsonObjectExtensions
{
    public static T Also<T>(this T value, Action<T> change)
    {
        change(value);
        return value;
    }
}
