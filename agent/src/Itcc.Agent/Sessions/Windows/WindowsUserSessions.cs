// Windows sessions and helper launch, as planning/15 section 8 describes it: WTSEnumerateSessions for the sessions (via
// WtsSessions), WTSGetActiveConsoleSessionId for the console, the user's SID from the session's own token (WTSQueryUserToken,
// needs LocalSystem; for an administrator it is the filtered, non-elevated token, so the helper never runs elevated).
// A helper is started with CreateProcessAsUser on that token after LoadUserProfile and CreateEnvironmentBlock, on
// winsta0\default, with the application path given separately and quoted again on the command line. The profile is unloaded
// and every handle closed when the helper process object is disposed.
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Itcc.Agent.Inventory.Windows;

namespace Itcc.Agent.Sessions.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class WindowsUserSessions : IUserSessions
{
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const int ProfileNoUi = 0x1;
    private const uint WaitObject0 = 0;

    public string? Unavailable => null;

    public IReadOnlyList<UserSession> List()
    {
        var console = (int)WTSGetActiveConsoleSessionId();
        var list = new List<UserSession>();
        foreach (var s in WtsSessions.UserSessions())
        {
            var sid = s.State == "Active" ? SidFromToken(s.SessionId) ?? s.Sid : s.Sid;
            list.Add(new UserSession(s.SessionId, s.State, s.FullName, sid, s.SessionId == console));
        }
        return list;
    }

    /// <summary>The SID of the session's token (the authority on who is signed in), or null when Windows does not give the token.</summary>
    private static string? SidFromToken(int sessionId)
    {
        if (!WTSQueryUserToken((uint)sessionId, out var token)) return null;
        try
        {
            using var identity = new WindowsIdentity(token);
            return identity.User?.Value;
        }
        catch (Exception e) when (e is ArgumentException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public IHelperProcess StartHelper(UserSession session, string helperExe, string pipeName)
    {
        if (!WTSQueryUserToken((uint)session.SessionId, out var token))
            throw new HelperLaunchException($"WTSQueryUserToken for session {session.SessionId} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        var profile = IntPtr.Zero;
        var environment = IntPtr.Zero;
        var userName = IntPtr.Zero;
        var desktop = IntPtr.Zero;
        var commandLine = IntPtr.Zero;
        var started = false;
        try
        {
            var name = session.Username.Contains('\\', StringComparison.Ordinal) ? session.Username[(session.Username.IndexOf('\\', StringComparison.Ordinal) + 1)..] : session.Username;
            userName = Marshal.StringToHGlobalUni(name);
            var info = new ProfileInfo { Size = Marshal.SizeOf<ProfileInfo>(), Flags = ProfileNoUi, UserName = userName };
            if (!LoadUserProfileW(token, ref info))
                throw new HelperLaunchException($"LoadUserProfile for {session.Username} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            profile = info.Profile;
            if (!CreateEnvironmentBlock(out environment, token, false))
                throw new HelperLaunchException($"CreateEnvironmentBlock for {session.Username} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

            desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
            commandLine = Marshal.StringToHGlobalUni($"\"{helperExe}\" run --session {session.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)} --pipe {pipeName}");
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktop };
            if (!CreateProcessAsUserW(token, helperExe, commandLine, IntPtr.Zero, IntPtr.Zero, false, CreateUnicodeEnvironment | CreateNewProcessGroup,
                    environment, Path.GetDirectoryName(helperExe), ref startup, out var process))
                throw new HelperLaunchException($"CreateProcessAsUser in session {session.SessionId} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            CloseHandle(process.Thread);
            started = true;
            return new NativeHelperProcess(process.Process, process.ProcessId, token, profile);
        }
        finally
        {
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (userName != IntPtr.Zero) Marshal.FreeHGlobal(userName);
            if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            if (commandLine != IntPtr.Zero) Marshal.FreeHGlobal(commandLine);
            if (!started)
            {
                if (profile != IntPtr.Zero) UnloadUserProfile(token, profile);
                CloseHandle(token);
            }
        }
    }

    private sealed class NativeHelperProcess(IntPtr process, int id, IntPtr token, IntPtr profile) : IHelperProcess
    {
        private int _disposed;
        public int Id => id;
        public bool HasExited => Volatile.Read(ref _disposed) == 1 || WaitForSingleObject(process, 0) == WaitObject0;

        public void Kill()
        {
            if (Volatile.Read(ref _disposed) == 0 && !HasExited) TerminateProcess(process, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            CloseHandle(process);
            if (profile != IntPtr.Zero) UnloadUserProfile(token, profile);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProfileInfo
    {
        public int Size;
        public int Flags;
        public IntPtr UserName;
        public IntPtr ProfilePath;
        public IntPtr DefaultPath;
        public IntPtr ServerName;
        public IntPtr PolicyPath;
        public IntPtr Profile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LoadUserProfileW(IntPtr token, ref ProfileInfo profileInfo);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnloadUserProfile(IntPtr token, IntPtr profile);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(IntPtr environment);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(IntPtr token, string applicationName, IntPtr commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
