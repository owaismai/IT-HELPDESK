// Who is logged on to this PC right now, from the Remote Desktop Services API (WTSEnumerateSessions +
// WTSQuerySessionInformation): session id, state, user and domain. Session 0 (services) and empty sessions are skipped.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Itcc.Agent.Inventory.Windows;

public sealed record WtsSession(int SessionId, string State, string Username, string? Domain, string? Sid)
{
    public string FullName => string.IsNullOrEmpty(Domain) ? Username : $"{Domain}\\{Username}";
}

[SupportedOSPlatform("windows")]
internal static partial class WtsSessions
{
    private const int WTSUserName = 5;
    private const int WTSDomainName = 7;
    private static readonly string[] States = ["Active", "Connected", "ConnectQuery", "Shadow", "Disconnected", "Idle", "Listen", "Reset", "Down", "Init"];

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(IntPtr memory);

    /// <summary>Sessions with a user in them. Throws Win32Exception if the API refuses.</summary>
    public static List<WtsSession> UserSessions()
    {
        var list = new List<WtsSession>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var buffer, out var count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + i * size);
                if (info.SessionId == 0) continue;
                var user = QueryString(info.SessionId, WTSUserName);
                if (string.IsNullOrEmpty(user)) continue;
                var domain = QueryString(info.SessionId, WTSDomainName);
                var state = info.State >= 0 && info.State < States.Length ? States[info.State] : info.State.ToString(System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new WtsSession(info.SessionId, state, user, domain, SidOf(domain, user)));
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
        return list;
    }

    private static string? QueryString(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    /// <summary>The SID of DOMAIN\user, or null when Windows cannot resolve it (e.g. a domain controller out of reach).</summary>
    public static string? SidOf(string? domain, string user)
    {
        try
        {
            var account = string.IsNullOrEmpty(domain) ? new NTAccount(user) : new NTAccount(domain, user);
            return ((SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (Exception e) when (e is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    /// <summary>DOMAIN\user for a SID, or null when it cannot be resolved.</summary>
    public static string? NameOf(string sid)
    {
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch (Exception e) when (e is IdentityNotMappedException or SystemException) { return null; }
    }
}
