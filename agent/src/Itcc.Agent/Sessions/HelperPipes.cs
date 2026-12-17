// Creates the agent's end of a helper pipe and tells who connected. On Windows the pipe \\.\pipe\itcc-<session>-<random>
// gets an explicit ACL (planning/02 T4): SYSTEM and Administrators full control, the session user's SID read/write only (so
// that user can neither create another instance nor change the ACL); FirstPipeInstance makes creation fail if anyone
// already holds the name. PipeOptions.CurrentUserOnly cannot be used: the server runs as SYSTEM and the client is the user.
// GetNamedPipeClientProcessId lets the agent check that the process on the other end is the helper it started. On other
// systems (tests, developer runs) the pipe is a plain one and no client check is possible.
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Itcc.Agent.Sessions;

public static partial class HelperPipes
{
    public const int BufferSize = 64 * 1024;

    public static NamedPipeServerStream CreateServer(string pipeName, string? userSid)
    {
        if (OperatingSystem.IsWindows()) return CreateWindows(pipeName, userSid ?? throw new ArgumentException("the session's user SID is needed for the pipe ACL", nameof(userSid)));
        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateWindows(string pipeName, string userSid)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(userSid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        // 64 KB each way: with 0-byte buffers every write waits until the other side reads it (pings to a busy helper).
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, BufferSize, BufferSize, security);
    }

    /// <summary>The process id of the client connected to <paramref name="pipe"/>; null when it cannot be told (not Windows).</summary>
    public static int? ClientProcessId(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid) ? (int)pid : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}
