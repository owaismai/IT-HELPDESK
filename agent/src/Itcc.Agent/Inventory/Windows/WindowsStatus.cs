// The heartbeat status and the enrolment identity on Windows: uptime, logged-on users (WTS), battery (Win32_Battery),
// pending reboot (registry); hostname, BIOS serial (Win32_BIOS), Windows edition (Win32_OperatingSystem) and build.
using System.Runtime.Versioning;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Inventory.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsStatusProvider(ILogger? logger = null) : IStatusProvider
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public HeartbeatStatus Current() => new()
    {
        UptimeS = Environment.TickCount64 / 1000,
        LoggedOn = Read(() => WtsSessions.UserSessions().Select(s => new LoggedOnUser { Sid = s.Sid, Username = s.FullName, Session = s.SessionId, State = s.State }).ToList(), "logged-on users"),
        Battery = Read(Battery, "battery"),
        RebootPending = Read(() => (bool?)WindowsRegistry.PendingReboot().Pending, "pending reboot"),
        WingetReady = null,           // known only after the sys.winget_ready tool runs (task 0.4+)
        AgentVersion = AgentInfo.Version,
    };

    /// <summary>Charge and charging state of the first battery; null when the PC has none (or it cannot be read).</summary>
    private static BatteryState? Battery()
    {
        var row = Wmi.First(Wmi.Cimv2, "Win32_Battery", ["EstimatedChargeRemaining", "BatteryStatus"]);
        if (row is null) return null;
        var percent = row["estimated_charge_remaining"]?.GetValue<long>();
        var status = row["battery_status"]?.GetValue<long>();
        return new BatteryState
        {
            Percent = percent is >= 0 and <= 100 ? (int)percent.Value : null,
            // 1 = discharging; 6-9 = charging. 2 (on mains, maybe not charging) and others: not known, left out.
            Charging = status switch { 1 => false, >= 6 and <= 9 => true, _ => null },
        };
    }

    private T? Read<T>(Func<T?> read, string what)
    {
        try { return read(); }
        catch (Exception e)
        {
            _logger.LogDebug("Heartbeat: {What} not measured ({Error})", what, e.Message);
            return default;
        }
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsMachineIdentity : BasicMachineIdentity
{
    public override string BiosSerial
    {
        get
        {
            try
            {
                var serial = (string?)Wmi.First(Wmi.Cimv2, "Win32_BIOS", ["SerialNumber"])?["serial_number"]
                    ?? (string?)Wmi.First(Wmi.Cimv2, "Win32_ComputerSystemProduct", ["IdentifyingNumber"])?["identifying_number"];
                return serial is null ? "" : Trim(serial, 128);
            }
            catch (Exception e) when (e is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                return "";
            }
        }
    }

    public override string OsEdition
    {
        get
        {
            try
            {
                var caption = (string?)Wmi.First(Wmi.Cimv2, "Win32_OperatingSystem", ["Caption"])?["caption"];
                if (caption is not null) return Trim(caption, 100);
            }
            catch (Exception e) when (e is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                // fall through to the registry
            }
            using var hklm = WindowsRegistry.LocalMachine();
            using var cv = hklm.OpenSubKey(WindowsRegistry.CurrentVersionPath);
            return Trim((cv is null ? null : WindowsRegistry.ReadString(cv, "ProductName")) ?? "", 100);
        }
    }

    public override string OsBuild => Trim(WindowsRegistry.Build() ?? Environment.OSVersion.Version.ToString(), 40);
}
