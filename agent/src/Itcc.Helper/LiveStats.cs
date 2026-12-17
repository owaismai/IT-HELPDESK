// Live numbers for the ITCC Support window (10 Dec 2026, the owner: "it must also show useful stats and info"): processor use,
// memory in use, free space on the Windows drive and time since the last restart. Read locally by the helper in the user's
// session (GetSystemTimes, GlobalMemoryStatusEx, DriveInfo, the tick count); nothing is sent anywhere. The inventory the agent
// reports (and the ITCC app page) has the rest.
using System.Globalization;
using System.Runtime.InteropServices;

namespace Itcc.Helper;

internal sealed partial class LiveStats
{
    public readonly record struct Sample(double? CpuPercent, double? MemoryPercent, double? MemoryUsedGb, double? MemoryTotalGb,
        string Drive, double? DiskFreeGb, double? DiskTotalGb, TimeSpan Uptime);

    private ulong _lastIdle, _lastTotal;

    public Sample Read()
    {
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            // kernel time includes idle time.
            ulong i = idle.Value, total = kernel.Value + user.Value;
            if (_lastTotal != 0 && total > _lastTotal) cpu = Math.Clamp(100.0 * (1.0 - (double)(i - _lastIdle) / (total - _lastTotal)), 0, 100);
            _lastIdle = i; _lastTotal = total;
        }
        double? memPct = null, memUsed = null, memTotal = null;
        var ms = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref ms) && ms.TotalPhys > 0)
        {
            memTotal = ms.TotalPhys / 1073741824.0;
            memUsed = (ms.TotalPhys - ms.AvailPhys) / 1073741824.0;
            memPct = ms.MemoryLoad;
        }
        var drive = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');
        double? free = null, size = null;
        try
        {
            var d = new DriveInfo(drive);
            if (d.IsReady) { free = d.AvailableFreeSpace / 1e9; size = d.TotalSize / 1e9; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { /* shown as "—" */ }
        return new Sample(cpu, memPct, memUsed, memTotal, drive, free, size, TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    /// <summary>"3 d 4 h", "5 h 12 min", "7 min".</summary>
    public static string Uptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(0, (int)t.TotalMinutes)} min";

    public static string Gb(double? v) => v is null ? "—" : v.Value >= 100 ? v.Value.ToString("0", CultureInfo.CurrentCulture) : v.Value.ToString("0.0", CultureInfo.CurrentCulture);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
