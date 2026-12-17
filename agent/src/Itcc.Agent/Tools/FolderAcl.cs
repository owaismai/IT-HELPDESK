// Restricts a folder the agent writes tools or their temporary files into to SYSTEM and Administrators (full control,
// inherited by everything inside, nothing else inherited), so a standard user can neither read nor swap a script that
// SYSTEM is about to run (planning/06_AGENT.md 9.1, 9.4). Only on Windows and only in an elevated process (a developer run
// as a normal user would otherwise lock itself out of its own folder).
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Itcc.Agent.Tools;

public static class FolderAcl
{
    /// <summary>Applies the SYSTEM + Administrators ACL when this is an elevated Windows process; returns whether it did.</summary>
    public static bool RestrictToSystemAndAdmins(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess) return false;
        Apply(new DirectoryInfo(directory));
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void Apply(DirectoryInfo dir)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        dir.SetAccessControl(security);
    }
}
