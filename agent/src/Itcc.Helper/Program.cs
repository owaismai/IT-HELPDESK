// itcc-helper.exe entry point. Commands: run (what the agent starts: run --session N --pipe itcc-N-<hex>), open (the default with no
// arguments: what the Start menu and desktop shortcut "ITCC Support" runs; it shows the running helper's ITCC Support window and exits),
// test-dialog (shows a consent dialog on the test VM; exit 0 = Allow, 1 = Not now, 2 = timed out) and version.
// It only ever talks to the pipe the agent named, in its own session, and runs nothing it was not sent over that pipe.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Itcc.Shared.Helper;

namespace Itcc.Helper;

internal static partial class Program
{
    private const string Usage = """
        ITCC helper (GOLDNET IT Control Centre). Started by the ITCC agent in each signed-in user's session.
          itcc-helper run --session <id> --pipe <name>   (what the agent runs)
          itcc-helper open                              show the ITCC Support window (the default with no arguments)
          itcc-helper test-dialog [--timeout <seconds>]  show a consent dialog (exit 0 Allow, 1 Not now, 2 timed out)
          itcc-helper version
        """;

    [GeneratedRegex("^itcc-[0-9]{1,5}-[0-9a-f]{32}$")]
    private static partial Regex PipeName();

    public static string Version { get; } = ReadVersion();

    [STAThread]
    private static int Main(string[] args)
    {
        var command = args.Length == 0 ? "open" : !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "run";
        var options = Options(args);
        switch (command)
        {
            case "version":
                Console.Out.WriteLine($"itcc-helper {Version}");
                Console.Out.Flush();
                return 0;
            case "test-dialog":
                return TestDialog(options);
            case "run":
                return Run(options);
            case "open":
                return Open();
            default:
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }

    private static int Run(IReadOnlyDictionary<string, string> options)
    {
        var log = new HelperLog();
        if (!options.TryGetValue("session", out var sessionText) || !int.TryParse(sessionText, NumberStyles.None, CultureInfo.InvariantCulture, out var session) ||
            !options.TryGetValue("pipe", out var pipe) || !PipeName().IsMatch(pipe))
        {
            log.Write("refused to start: --session <id> and --pipe itcc-<id>-<32 hex> are required");
            return 2;
        }
        var mine = Process.GetCurrentProcess().SessionId;
        if (session != mine || !pipe.StartsWith($"itcc-{mine}-", StringComparison.Ordinal))
        {
            log.Write($"refused to start: told session {session} / pipe {pipe}, but this process is in session {mine}");
            return 2;
        }
        using var single = new Mutex(false, @"Local\ITCC-Helper");
        bool owned;
        try { owned = single.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            log.Write("another ITCC helper is running in this session; exiting");
            return 3;
        }
        try
        {
            log.Write($"itcc-helper {Version} starting in session {session} on pipe {pipe}");
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // The Start menu shortcut carries the same ID: a pinned "ITCC Support" and its window are one taskbar button.
            _ = SetCurrentProcessExplicitAppUserModelID(Itcc.Shared.Helper.HelperAppId.Value);
            using var app = new HelperApp(session, pipe, log);
            Application.Run(app);
            log.Write($"itcc-helper exiting: {app.ExitReason}");
            return 0;
        }
        finally
        {
            single.ReleaseMutex();
        }
    }

    // The shortcut's command: the helper the agent started in this session waits on Local\ITCC-Support-Open and shows the window.
    // This process runs nothing else and talks to nobody: without a running helper it says so in plain words.
    private static int Open()
    {
        if (EventWaitHandle.TryOpenExisting(HelperApp.OpenSupportEvent, out var open))
        {
            using (open) open.Set();
            return 0;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        MessageBox.Show("ITCC is not running for you right now, so ITCC Support cannot open.\r\n\r\nPlease wait a minute after signing in to Windows and try again. " +
            "If it still does not open, restart the PC or contact Mikroserv.", "Mikroserv IT Support", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 1;
    }

    private static int TestDialog(IReadOnlyDictionary<string, string> options)
    {
        var seconds = options.TryGetValue("timeout", out var t) && int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var s)
            ? Math.Clamp(s, HelperMessages.MinConsentTimeoutS, HelperMessages.MaxConsentTimeoutS) : 30;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var form = new ConsentForm("GOLDNET IT Control Centre (test)",
            "This is a test of the ITCC consent dialog.\r\nNothing will run, whatever you choose.", TimeSpan.FromSeconds(seconds));
        Application.Run(form);
        Console.Out.WriteLine($"answer={form.Answer}");
        return form.Answer switch { ConsentAnswers.Allow => 0, ConsentAnswers.Deny => 1, _ => 2 };
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = args[i][2..];
            o[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "";
        }
        return o;
    }

    private static string ReadVersion()
    {
        var informational = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational)) return typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? informational[..plus] : informational;
    }

    [System.Runtime.InteropServices.LibraryImport("shell32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);
}
