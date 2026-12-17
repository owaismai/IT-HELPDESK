// The "ITCC Support" Start menu entry (10 Dec 2026, the owner: "Start menu, proper how it should be fine win11 and 10"). The MSI
// makes it, but a PC that got the Support window through a self-update has neither the shortcut nor its target. So at every start
// the agent (SYSTEM) keeps both:
//   C:\Program Files\ITCC\ITCC Support.exe  a copy of the running version's itcc-helper.exe (outside versions\, so the shortcut's
//                                           target never moves); copied when missing or older than the running helper, never
//                                           downgraded (an MSI's newer copy wins)
//   %ProgramData%\Microsoft\Windows\Start Menu\Programs\ITCC Support.lnk   for every user, Windows 10 and 11 alike (All apps,
//                                           search "ITCC"); its System.AppUserModel.ID is the helper's (HelperAppId.Value), so a
//                                           pinned taskbar icon and the ITCC Support window are one taskbar button
// Written again when missing or made by an older rule (state\start_menu.txt); a failure is logged and tried at the next start.
// Only on Windows and only when the agent runs from the installed layout (Program Files\ITCC\versions\<v>\).
// Never through the framework's ComTypes interfaces (11 Dec 2026): the build trims System.Private.CoreLib, which drops the
// methods of its COM interfaces that nothing calls, so the vtable slots shift. ComTypes.IPersistFile.Save then called GetClassID,
// which wrote a GUID into the path string, and agent 0.6.0 stopped at every start ("Null character in path") until the host rolled
// it back. Every COM interface is declared here, in full, in this (untrimmed) assembly; StartMenuEntryTests checks it.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Itcc.Shared.Config;
using Itcc.Shared.Helper;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public static class StartMenuEntry
{
    /// <summary>The stable copy of the helper (ITCC Support.exe) keeps its name; the Start menu entry is the brand's (10 Dec 2026).</summary>
    public const string Name = "ITCC Support";
    /// <summary>10 Dec 2026, the owner: "Mikroserv is our brand" (first misspelt Milroserv, corrected 11 Dec 2026). The entries
    /// before (OldLinks) are removed.</summary>
    public const string LinkName = "Mikroserv IT Support";
    /// <summary>Bump when the shortcut's contents change, so every PC writes it again once.</summary>
    public const string Rule = "3";
    /// <summary>Start menu entries of earlier versions: ITCC's own name, and the misspelt brand of agents 0.6.0-0.6.3 (test PC only).</summary>
    public static readonly string[] OldLinks = [Name, "Milroserv IT Support"];

    public static string SupportExe(AgentPaths paths) => Path.Combine(paths.ProgramDir, Name + ".exe");
    public static string StampFile(AgentPaths paths) => Path.Combine(paths.State, "start_menu.txt");

    /// <summary>True when the agent runs from &lt;ProgramDir&gt;\versions\&lt;v&gt;\ (an installed PC, not a developer run).</summary>
    public static bool IsInstalledLayout(AgentPaths paths, string baseDirectory) =>
        string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory)) ?? ""),
            Path.GetFullPath(paths.Versions), StringComparison.OrdinalIgnoreCase);

    /// <summary>Copy when there is no copy, its version cannot be read, or it is older than the running helper.</summary>
    public static bool NeedsCopy(Version? have, Version? running) => running is not null && (have is null || have < running);

    public static void Ensure(AgentPaths paths, ILogger logger)
    {
        if (!OperatingSystem.IsWindows() || !IsInstalledLayout(paths, AppContext.BaseDirectory)) return;
        try { EnsureWindows(paths, logger); }
        catch (Exception e)            // the Start menu entry never stops the agent, whatever goes wrong in it
        {
            logger.LogWarning("Start menu entry {Name}: {Message} (tried again at the next start)", Name, e.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureWindows(AgentPaths paths, ILogger logger)
    {
        var helper = AgentParts.HelperExe(paths);
        var target = SupportExe(paths);
        if (!File.Exists(helper)) return;
        var changed = false;
        if (NeedsCopy(File.Exists(target) ? VersionOf(target) : null, VersionOf(helper)))
        {
            var temp = target + ".new";
            File.Copy(helper, temp, overwrite: true);
            File.Move(temp, target, overwrite: true);      // IOException while someone is starting it: next start
            logger.LogInformation("{Target} is now the helper of agent {Version}", target, AgentInfo.Version);
            changed = true;
        }
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrEmpty(programs)) return;
        var link = Path.Combine(programs, LinkName + ".lnk");
        foreach (var name in OldLinks)
        {
            var old = Path.Combine(programs, name + ".lnk");
            if (File.Exists(old)) { File.Delete(old); changed = true; }
        }
        var stamp = StampFile(paths);
        var stamped = File.Exists(stamp) && File.ReadAllText(stamp).Trim() == Rule;
        if (File.Exists(link) && stamped && !changed) return;
        Directory.CreateDirectory(programs);
        ShellLink.Write(link, target, paths.ProgramDir, "Mikroserv IT Support: chat with IT, check this PC, switch remote help on or off", HelperAppId.Value);
        File.WriteAllText(stamp, Rule);
        logger.LogInformation("Start menu entry written: {Link} -> {Target}", link, target);
    }

    private static Version? VersionOf(string file)
    {
        var v = FileVersionInfo.GetVersionInfo(file);
        return v.FileMajorPart == 0 && v.FileMinorPart == 0 && v.FileBuildPart == 0 && v.FilePrivatePart == 0
            ? null : new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
    }

    /// <summary>A .lnk through the shell's own ShellLink object (IShellLinkW, IPropertyStore for the AppUserModelID, IPersistFile).</summary>
    [SupportedOSPlatform("windows")]
    private static class ShellLink
    {
        public static void Write(string link, string target, string workingDir, string description, string appId)
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), throwOnError: true)!;
            var obj = Activator.CreateInstance(type)!;
            try
            {
                var sl = (IShellLinkW)obj;
                sl.SetPath(target);
                sl.SetArguments("");
                sl.SetWorkingDirectory(workingDir);
                sl.SetDescription(description);
                sl.SetIconLocation(target, 0);
                var store = (IPropertyStore)obj;
                var key = new PropertyKey { Fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Pid = 5 };   // System.AppUserModel.ID
                var value = new PropVariant { Vt = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(appId) };
                try
                {
                    Check(store.SetValue(ref key, ref value));
                    Check(store.Commit());
                }
                finally { Marshal.FreeCoTaskMem(value.Pointer); }
                var temp = link + ".new";
                ((IPersistFile)obj).Save(temp, true);
                File.Move(temp, link, overwrite: true);
            }
            finally { Marshal.FinalReleaseComObject(obj); }
        }

        private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey { public Guid Fmtid; public uint Pid; }

        // PROPVARIANT: vt, three reserved words, then the value (a pointer for VT_LPWSTR); 24 bytes on x64.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort Vt;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int max, IntPtr findData, uint flags);
            void GetIDList(out IntPtr idl);
            void SetIDList(IntPtr idl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int max);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int max);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int max);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int showCmd);
            void SetShowCmd(int showCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int max, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr hwnd, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid clsid);                                       // IPersist
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string? fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }
    }
}
