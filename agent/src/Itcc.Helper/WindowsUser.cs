// Who the helper runs as, for its attached message: the user's SID and DOMAIN\user from its own token, the display name
// from GetUserNameEx(NameDisplay) when Windows has one (domain accounts; null for most local accounts), and the session.
// The agent checks the SID and session against what Windows told it, so these are the helper's claims, not its proof.
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Itcc.Shared.Helper;

namespace Itcc.Helper;

internal static partial class WindowsUser
{
    private const int NameDisplay = 3;

    public static HelperIdentity Current(int sessionId, string helperVersion)
    {
        using var me = WindowsIdentity.GetCurrent();
        var sid = me.User?.Value ?? throw new InvalidOperationException("this process has no user SID");
        return new HelperIdentity(sid, me.Name, DisplayName(), sessionId, helperVersion);
    }

    private static unsafe string? DisplayName()
    {
        const int capacity = 257;
        var size = (uint)capacity;
        char* buffer = stackalloc char[capacity];
        if (!GetUserNameExW(NameDisplay, buffer, ref size) || size == 0 || size >= capacity) return null;
        var name = new string(buffer, 0, (int)size).Trim();
        return HelperMessages.PlainText(name, 1, HelperMessages.MaxName) ? name : null;
    }

    [LibraryImport("secur32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetUserNameExW(int nameFormat, char* buffer, ref uint size);
}
