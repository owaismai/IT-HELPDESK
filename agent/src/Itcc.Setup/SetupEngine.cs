// What the Mikroserv IT Support setup does, in install.ps1's order (agent/installer/install.ps1 is the reference): read the released
// build from the server (/download/windows/latest.json), download the agent, host and helper and refuse any whose sha256 differs, stop
// the running service, lay the files down with the same folder permissions, write versions\current.json, register the PC without a
// code (itcc-agent enrol --request; a PC that is already registered keeps its registration), register and start the "ITCC Host"
// service, add the Apps & features entry (the setup copies itself next to the programs for "Uninstall"), wait for the first heartbeat
// and the user's helper. PowerShell 7 is not part of this download: the agent fetches it later (Runtime/PwshProvisioner.cs).
// A PC that already runs a newer agent than the released one keeps it (nothing is downgraded).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Itcc.Setup;

/// <summary>What the person chose on the "This computer" page.</summary>
internal sealed class SetupChoices
{
    public bool Cloud { get; set; } = true;
    public string? PcName { get; set; }
    public string? Person { get; set; }
    public string? Company { get; set; }
    public string? Contact { get; set; }
    public string? Note { get; set; }
}

internal sealed class SetupProgress
{
    public SetupProgress(int step, int percent, string text) { Step = step; Percent = percent; Text = text; }
    public int Step { get; }
    public int Percent { get; }
    public string Text { get; }
}

internal sealed class SetupEngine
{
    public static readonly string[] Programs = Latest.Programs;
    public static readonly string[] Steps =
    {
        "Checking for the latest version", "Downloading Mikroserv IT Support", "Stopping the previous version", "Installing the programs",
        "Registering this computer", "Starting the support service", "Adding Mikroserv IT Support to Windows", "Connecting to Mikroserv",
    };
    public const string ServiceName = "ITCC Host";
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MikroservITSupport";
    public const string SetupCopyName = "Mikroserv-IT-Support-Setup.exe";
    public const string OpenEvent = @"Local\ITCC-Support-Open";

    private readonly string _server;
    private readonly Action<SetupProgress> _report;
    public SetupEngine(string server, Action<SetupProgress> report) { _server = server.TrimEnd('/'); _report = report; }

    public static string ProgramDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ITCC");
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ITCC");
    public static string SupportExe => Path.Combine(ProgramDir, "ITCC Support.exe");

    public string? InstalledVersion { get; private set; }
    public string? DeviceId { get; private set; }
    public string? DeviceStatus { get; private set; }
    public bool WasRegistered { get; private set; }
    public bool HelperStarted { get; private set; }

    private void Report(int step, int percent, string text) => _report(new SetupProgress(step, percent, text));

    public async Task RunAsync(SetupChoices choices, CancellationToken ct)
    {
        if (!Environment.Is64BitOperatingSystem) throw new SetupException("Mikroserv IT Support needs 64-bit Windows 10 or 11.");
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MikroservSetup/1.0");
        var started = DateTime.UtcNow;

        // 1. What is released.
        Report(0, 0, "Asking the Mikroserv server for the latest version…");
        Latest latest;
        try { latest = Latest.Parse(await GetStringAsync(http, $"{_server}/download/windows/latest.json", ct)); }
        catch (HttpRequestException e) { throw new SetupException($"The Mikroserv server ({new Uri(_server).Host}) could not be reached: {e.Message}. Please check the internet connection and try again."); }
        catch (InvalidDataException e) { throw new SetupException($"The Mikroserv server sent an answer that could not be used ({e.Message})."); }

        var have = ReadCurrentVersion();
        var keep = have is not null && Compare(have, latest.Version) >= 0 && File.Exists(Path.Combine(ProgramDir, "versions", have, "itcc-agent.exe"));
        var version = keep ? have! : latest.Version;
        var versionDir = Path.Combine(ProgramDir, "versions", version);

        // 2. Download and check.
        var temp = Path.Combine(Path.GetTempPath(), "MikroservSetup-" + latest.Version);
        if (!keep)
        {
            Directory.CreateDirectory(temp);
            long total = latest.Files.Where(f => Programs.Contains(f.Name)).Sum(f => f.Size), done = 0;
            foreach (var name in Programs)
            {
                var f = latest.Files.First(x => x.Name == name);
                var target = Path.Combine(temp, name);
                if (!File.Exists(target) || Sha256(target) != f.Sha256)
                    await DownloadAsync(http, $"{_server}/download/windows/{name}", target, n => Report(1, (int)((done + n) * 100 / Math.Max(1, total)),
                        $"Downloading {Mb(done + n)} of {Mb(total)}…"), ct);
                if (Sha256(target) != f.Sha256)
                {
                    File.Delete(target);
                    throw new SetupException($"The downloaded {name} is damaged (its checksum does not match). Please run the setup again.");
                }
                done += f.Size;
            }
        }
        Report(1, 100, keep ? $"Version {version} is already installed." : $"Downloaded and checked version {version}.");

        // 3. Stop what runs.
        Report(2, 0, "Stopping the previous version…");
        if (ServiceExists())
        {
            Run("sc.exe", $"stop \"{ServiceName}\"", ok: _ => true);
            for (var i = 0; i < 30 && !ServiceStopped(); i++) await Task.Delay(1000, ct);
        }
        foreach (var p in new[] { "itcc-agent", "itcc-helper", "ITCC Support" }.SelectMany(Process.GetProcessesByName))
        {
            try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { /* gone already, or not ours to stop */ }
            finally { p.Dispose(); }
        }
        Report(2, 100, "Stopped.");

        // 4. Files and permissions (as install.ps1: SYSTEM and Administrators full, Users read and run the programs only).
        Report(3, 10, "Creating the program folders…");
        foreach (var d in new[] { ProgramDir, versionDir, DataDir }) Directory.CreateDirectory(d);
        foreach (var sub in new[] { "keys", "state", "journal", "tools", "packages", "backups", "logs", "tmp" }) Directory.CreateDirectory(Path.Combine(DataDir, sub));
        const string system = "*S-1-5-18", admins = "*S-1-5-32-544", users = "*S-1-5-32-545";
        Run("icacls.exe", $"\"{ProgramDir}\" /inheritance:r /grant:r {system}:(OI)(CI)F {admins}:(OI)(CI)F {users}:(OI)(CI)RX /C /Q");
        Run("icacls.exe", $"\"{DataDir}\" /inheritance:r /grant:r {system}:(OI)(CI)F {admins}:(OI)(CI)F /C /Q");
        foreach (var priv in new[] { "keys", "tools", "tmp" })
            Run("icacls.exe", $"\"{Path.Combine(DataDir, priv)}\" /inheritance:r /grant:r {system}:(OI)(CI)F {admins}:(OI)(CI)F /C /Q");
        if (!keep)
        {
            Report(3, 50, "Copying the programs…");
            Copy(Path.Combine(temp, "itcc-host.exe"), Path.Combine(ProgramDir, "itcc-host.exe"));
            foreach (var name in Programs) Copy(Path.Combine(temp, name), Path.Combine(versionDir, name));
            File.WriteAllText(Path.Combine(ProgramDir, "versions", "current.json"), "{\"version\":\"" + version + "\"}", new UTF8Encoding(false));
            var pending = Path.Combine(ProgramDir, "versions", "pending.json");
            if (File.Exists(pending)) File.Delete(pending);
        }
        // The copy Apps & features runs for "Uninstall".
        var self = Process.GetCurrentProcess().MainModule?.FileName;
        var setupCopy = Path.Combine(ProgramDir, SetupCopyName);
        if (self is not null && !string.Equals(Path.GetFullPath(self), Path.GetFullPath(setupCopy), StringComparison.OrdinalIgnoreCase)) Copy(self, setupCopy);
        InstalledVersion = version;
        Report(3, 100, $"Mikroserv IT Support {version} is in {ProgramDir}.");

        // 5. Registration (no code: the PC waits for a technician's approval).
        var agent = Path.Combine(versionDir, "itcc-agent.exe");
        Report(4, 20, "Checking whether this computer is registered…");
        var status = Run(agent, "status", ok: _ => true);
        WasRegistered = Regex.IsMatch(status.Output, "\"enrolled\"\\s*:\\s*true");
        if (!WasRegistered)
        {
            Report(4, 50, choices.Cloud ? "Asking to add this computer to Mikroserv cloud…" : "Registering this computer for local support…");
            var args = new StringBuilder($"enrol --request --server {Quote(_server)}");
            if (choices.Cloud) args.Append(" --cloud");
            void Opt(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) args.Append(' ').Append("--").Append(name).Append(' ').Append(Quote(Clean(value!))); }
            Opt("pc-name", choices.PcName); Opt("person", choices.Person); Opt("company", choices.Company); Opt("contact", choices.Contact); Opt("note", choices.Note);
            var enrol = Run(agent, args.ToString(), ok: _ => true);
            if (enrol.Exit != 0)
                throw new SetupException("This computer could not be registered with Mikroserv: " + LastLines(enrol.Output));
            DeviceId = Regex.Match(enrol.Output, "^device_id=(\\d+)", RegexOptions.Multiline).Groups[1].Value;
            DeviceStatus = Regex.Match(enrol.Output, "^status=(\\w+)", RegexOptions.Multiline).Groups[1].Value;
        }
        else
        {
            DeviceId = Regex.Match(status.Output, "\"device_id\"\\s*:\\s*(\\d+)").Groups[1].Value;
            DeviceStatus = Regex.Match(status.Output, "\"device_status\"\\s*:\\s*\"(\\w+)\"").Groups[1].Value;
        }
        Report(4, 100, WasRegistered ? "This computer was registered already." : "Registered.");

        // 6. The service.
        Report(5, 20, "Registering the support service…");
        var bin = SetupArgs.ScBinPath(Path.Combine(ProgramDir, "itcc-host.exe"));
        if (ServiceExists()) Run("sc.exe", $"config \"{ServiceName}\" binPath= {bin} start= auto");
        else Run("sc.exe", $"create \"{ServiceName}\" binPath= {bin} start= auto DisplayName= \"ITCC Host\"");
        Run("sc.exe", $"description \"{ServiceName}\" \"Mikroserv IT Support: runs the support agent and installs or rolls back its updates.\"");
        Run("sc.exe", $"failure \"{ServiceName}\" reset= 86400 actions= restart/5000/restart/30000/restart/60000");
        Run("sc.exe", $"start \"{ServiceName}\"", ok: r => r.Exit == 0 || r.Output.Contains("1056"));   // 1056 = already running
        Report(5, 100, "The support service is running.");

        // 7. Apps & features.
        Report(6, 50, "Adding Mikroserv IT Support to Apps & features…");
        using (var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).CreateSubKey(UninstallKey))
        {
            key!.SetValue("DisplayName", "Mikroserv IT Support");
            key.SetValue("DisplayVersion", version);
            key.SetValue("Publisher", "Mikroserv");
            key.SetValue("DisplayIcon", File.Exists(SupportExe) ? SupportExe : Path.Combine(versionDir, "itcc-helper.exe"));
            key.SetValue("InstallLocation", ProgramDir);
            key.SetValue("UninstallString", $"\"{setupCopy}\" /uninstall");
            key.SetValue("URLInfoAbout", "https://mikroserv.co.za");
            key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(DirSize(ProgramDir) / 1024), RegistryValueKind.DWord);
        }
        Report(6, 100, "Added.");

        // 8. First contact, the Start menu entry the agent makes, and the user's helper (the app).
        Report(7, 10, "Waiting for the first contact with Mikroserv…");
        var beat = Path.Combine(DataDir, "state", "last_ok_heartbeat");
        for (var i = 0; i < 45; i++)
        {
            var contact = File.Exists(beat) && File.GetLastWriteTimeUtc(beat) >= started.AddSeconds(-5);
            HelperStarted = Process.GetProcessesByName("itcc-helper").Length > 0;
            if (contact && HelperStarted && File.Exists(SupportExe)) break;
            Report(7, Math.Min(95, 10 + i * 2), contact ? "Connected. Starting the app…" : "Waiting for the first contact with Mikroserv…");
            await Task.Delay(2000, ct);
        }
        Report(7, 100, "Done.");
        try { Directory.Delete(temp, true); } catch (Exception) { /* the temp folder goes with the next clean-up */ }
    }

    /// <summary>Opens the app (the ITCC Support window) in the person's own, not elevated, session.</summary>
    public static void OpenApp()
    {
        try
        {
            using var ev = System.Threading.EventWaitHandle.OpenExisting(OpenEvent);
            ev.Set();
            return;
        }
        catch (Exception) { /* no running helper yet, or not reachable: start it through Explorer (not elevated) */ }
        var exe = File.Exists(SupportExe) ? SupportExe : null;
        if (exe is not null) Process.Start(new ProcessStartInfo("explorer.exe", Quote(exe)) { UseShellExecute = false })?.Dispose();
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------

    internal static int Compare(string a, string b) => Latest.Compare(a, b);

    internal static string Quote(string s) => SetupArgs.Quote(s);
    internal static string Clean(string s) => new string(s.Trim().Where(c => !char.IsControl(c)).ToArray());
    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
    private static string LastLines(string s) => string.Join(" ", s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Reverse().Take(2).Reverse());

    internal static string? ReadCurrentVersion()
    {
        try
        {
            var json = File.ReadAllText(Path.Combine(ProgramDir, "versions", "current.json"));
            var m = Regex.Match(json, "\"version\"\\s*:\\s*\"([0-9A-Za-z._-]+)\"");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Sha256(string file)
    {
        using var sha = SHA256.Create();
        using var s = File.OpenRead(file);
        return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
    }

    private static void Copy(string from, string to)
    {
        var tmp = to + ".new";
        File.Copy(from, tmp, true);
        if (File.Exists(to)) File.Delete(to);
        File.Move(tmp, to);
    }

    private static long DirSize(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (Exception) { return 0; }
    }

    private static async Task<string> GetStringAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var res = await http.GetAsync(url, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) throw new SetupException("Mikroserv IT Support is not published on the server yet. Please try again later.");
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync();
    }

    private static async Task DownloadAsync(HttpClient http, string url, string file, Action<long> progress, CancellationToken ct)
    {
        using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        using var src = await res.Content.ReadAsStreamAsync();
        using var dst = File.Create(file);
        var buf = new byte[81920];
        long n = 0, last = 0;
        int read;
        while ((read = await src.ReadAsync(buf, 0, buf.Length, ct)) > 0)
        {
            await dst.WriteAsync(buf, 0, read, ct);
            n += read;
            if (n - last > 512 * 1024) { progress(n); last = n; }
        }
        progress(n);
    }

    internal sealed class RunResult
    {
        public RunResult(int exit, string output) { Exit = exit; Output = output; }
        public int Exit { get; }
        public string Output { get; }
    }

    internal static RunResult Run(string exe, string args, Func<RunResult, bool>? ok = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        Process? started;
        try { started = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) { throw new SetupException(StartRefused(exe, e)); }
        using var p = started ?? throw new SetupException($"{Path.GetFileName(exe)} could not be started.");
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(180_000)) { try { p.Kill(); } catch (Exception) { } throw new SetupException($"{Path.GetFileName(exe)} did not finish in 3 minutes."); }
        var r = new RunResult(p.ExitCode, output + err.Result);
        if (!(ok ?? (x => x.Exit == 0))(r)) throw new SetupException($"{Path.GetFileName(exe)} {args} failed (exit code {r.Exit}): {LastLines(r.Output)}");
        return r;
    }

    /// <summary>Plain words for a program Windows would not start. 4551 (ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION) and 4556 are
    /// Smart App Control or an App Control (WDAC) policy refusing an unsigned program; 1260 is a software restriction / AppLocker policy;
    /// 225 is Defender calling it a threat. Seen on a Windows 11 PC on 11 Dec 2026 (agent 0.6.4, unsigned).</summary>
    internal static string StartRefused(string exe, System.ComponentModel.Win32Exception e)
    {
        var name = Path.GetFileName(exe);
        switch (e.NativeErrorCode)
        {
            case 4551: case 4556:
                return $"Windows blocked {name} (\"An Application Control policy has blocked this file\"). This is Smart App Control or a company " +
                       "App Control policy, which stops programs that are not signed with a certificate it trusts, and this build of Mikroserv IT " +
                       "Support is not signed yet. Please contact Mikroserv for a signed version.";
            case 1260:
                return $"Windows blocked {name}: a software restriction or AppLocker policy on this PC does not allow it. Please ask the PC's administrator.";
            case 225:
                return $"Windows Defender blocked {name} as a threat. Please tell Mikroserv; do not turn Defender off.";
            default:
                return $"{name} could not be started: {e.Message} (Windows error {e.NativeErrorCode}).";
        }
    }

    private static bool ServiceExists() => Run("sc.exe", $"query \"{ServiceName}\"", ok: _ => true).Exit == 0;
    private static bool ServiceStopped() { var r = Run("sc.exe", $"query \"{ServiceName}\"", ok: _ => true); return r.Exit != 0 || r.Output.Contains("STOPPED"); }

    // ---- uninstall ----------------------------------------------------------------------------------------------------------

    /// <summary>uninstall.ps1's steps: the service, the processes, the programs, the Start menu entry, the data, the Apps entry.</summary>
    public static void Uninstall(Action<string> say)
    {
        say("Stopping the support service…");
        if (ServiceExists())
        {
            Run("sc.exe", $"stop \"{ServiceName}\"", ok: _ => true);
            for (var i = 0; i < 20 && !ServiceStopped(); i++) Thread.Sleep(1000);
            Run("sc.exe", $"delete \"{ServiceName}\"", ok: _ => true);
        }
        foreach (var p in new[] { "itcc-agent", "itcc-host", "itcc-helper", "ITCC Support" }.SelectMany(Process.GetProcessesByName))
        {
            try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { }
            finally { p.Dispose(); }
        }
        foreach (var p in Process.GetProcessesByName("pwsh"))
        {
            try { if (p.MainModule?.FileName?.StartsWith(ProgramDir + "\\", StringComparison.OrdinalIgnoreCase) == true) p.Kill(); } catch (Exception) { }
            finally { p.Dispose(); }
        }
        say("Removing the programs…");
        for (var i = 0; i < 5 && Directory.Exists(ProgramDir); i++)
        {
            try { Directory.Delete(ProgramDir, true); } catch (Exception) when (i < 4) { Thread.Sleep(1500); } catch (Exception) { }
        }
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        foreach (var name in new[] { "ITCC Support.lnk", "Mikroserv IT Support.lnk" })
        {
            var link = Path.Combine(programs, name);
            if (File.Exists(link)) File.Delete(link);
        }
        say("Removing the data (device key, logs)…");
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch (Exception) { }
        RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        say("Mikroserv IT Support was removed.");
    }
}

internal sealed class SetupException : Exception
{
    public SetupException(string message) : base(message) { }
}
