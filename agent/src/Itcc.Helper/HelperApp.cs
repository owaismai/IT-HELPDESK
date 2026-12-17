// The running helper: the tray icon with its menu ("ITCC Support…", "Fix a problem", "Install an app", "My PC", "About ITCC"), the pipe
// connection to the agent (HelperConnection, on a background task) and the WinForms user interface it uses for consent
// dialogs and toasts. The three page items ask the agent for a one-time staff link and open it in the default browser;
// the link must be on the ITCC server the agent named. When the pipe ends, the helper exits (the agent starts a new one).
// When Windows ends the session (SystemEvents.SessionEnding: sign-out, restart, shutdown) running user steps are answered
// with session_ended before Windows closes the helper, so the job says why it stopped.
// ITCC Support (10 Dec 2026): the window (SupportForm) opens from the tray (first item, or a double-click) and from the Start
// menu / desktop shortcut, which runs "itcc-helper open": that only sets the session's event Local\ITCC-Support-Open, which this
// helper waits on. The tray icon shows a green dot and says until when while support is on; a balloon says when it ended.
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Itcc.Shared.Helper;
using Itcc.Shared.Tools;

namespace Itcc.Helper;

internal sealed class HelperApp : ApplicationContext
{
    private readonly HelperLog _log;
    private readonly Control _ui = new();
    private readonly NotifyIcon _tray;
    private readonly Icon _icon;
    private readonly Icon _iconOn;
    private readonly EventWaitHandle _openSupport;
    private readonly RegisteredWaitHandle _openWait;
    private SupportForm? _support;
    private bool? _supportOn;

    /// <summary>The event "itcc-helper open" (the Start menu and desktop shortcut) sets to show the ITCC Support window.</summary>
    public const string OpenSupportEvent = @"Local\ITCC-Support-Open";
    private readonly CancellationTokenSource _stop = new();
    private readonly HelperIdentity _me;
    private HelperConnection? _connection;

    public string ExitReason { get; private set; } = "closed";

    public HelperApp(int sessionId, string pipeName, HelperLog log)
    {
        _log = log;
        _ui.CreateControl();
        _ = _ui.Handle;                                         // the window that marshals work onto the UI thread
        _me = WindowsUser.Current(sessionId, Program.Version);
        _icon = TrayIcon.Create();
        _iconOn = TrayIcon.Create(supportOn: true);
        var menu = new ContextMenuStrip();
        var supportItem = menu.Items.Add("Mikroserv IT Support…", null, (_, _) => ShowSupport());
        supportItem.Font = new Font(supportItem.Font, FontStyle.Bold);
        menu.Items.Add("Chat with IT && check my PC…", null, (_, _) => OpenPage("app"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Fix a problem", null, (_, _) => OpenPage("help"));
        menu.Items.Add("Install an app", null, (_, _) => OpenPage("install"));
        menu.Items.Add("My PC", null, (_, _) => OpenPage("device"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("About", null, (_, _) => About());
        _tray = new NotifyIcon { Icon = _icon, Text = "Mikroserv IT Support", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowSupport();
        _cloudTimer.Tick += (_, _) => CheckCloud();
        _openSupport = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSupportEvent);
        _openWait = ThreadPool.RegisterWaitForSingleObject(_openSupport, (_, _) =>
        {
            if (!_ui.IsDisposed) _ui.BeginInvoke(ShowSupport);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        _ = Task.Run(() => ConnectAsync(pipeName));
    }

    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        var why = e.Reason == Microsoft.Win32.SessionEndReasons.Logoff
            ? $"{_me.Username} is signing out of Windows"
            : "Windows is restarting or shutting down";
        _log.Write($"session ending: {why}");
        var connection = _connection;
        if (connection is null) return;
        // Windows gives a closing app a few seconds; the answers must be written before it goes.
        try { connection.SessionEndingAsync(why, TimeSpan.FromSeconds(2)).Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException ex) { _log.Write($"session_ended answers failed: {ex.GetBaseException().Message}"); }
    }

    private async Task ConnectAsync(string pipeName)
    {
        try
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(TimeSpan.FromSeconds(30), _stop.Token);
            var steps = new UserStepExecutor(OperatingSystem.IsWindows() ? WindowsPowerShellRunner.ForUser() : new PwshRunner(),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ITCC"), Path.GetTempPath());
            var connection = new HelperConnection(pipe, _me, new WinFormsUserInterface(_ui, _tray), steps, log: _log.Write);
            connection.SupportChanged += state => { if (!_ui.IsDisposed) _ui.BeginInvoke(() => SupportChanged(state)); };
            _connection = connection;
            // Once attached: ask how support stands, so the tray icon is right from the start.
            _ = connection.Attached.ContinueWith(async t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                if (!_ui.IsDisposed) _ui.BeginInvoke(CheckCloud);
                try { await connection.RequestSupportAsync(SupportActions.Status, null, null, _stop.Token); }
                catch (Exception e) when (e is HelperRequestException or OperationCanceledException or IOException or ObjectDisposedException) { _log.Write($"support status not read: {e.Message}"); }
            }, TaskScheduler.Default);
            await connection.RunAsync(_stop.Token);
            ExitReason = "the agent closed the pipe";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ExitReason = $"{e.GetType().Name}: {e.Message}";
            _log.Write($"connection ended: {ExitReason}");
        }
        finally
        {
            if (!_ui.IsDisposed) _ui.BeginInvoke(ExitThread);
        }
    }

    private void OpenPage(string page)
    {
        var connection = _connection;
        if (connection is null)
        {
            Toast("ITCC is starting", "Please try again in a moment.");
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var url = await connection.RequestStaffTokenAsync(page, _stop.Token);
                _log.Write($"opening the {page} page");
                if (page != "app" || !OpenAppWindow(url)) Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            catch (HelperRequestException e)
            {
                Toast("Mikroserv IT Support", e.Message);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                _log.Write($"could not open the {page} page: {e.Message}");
                Toast("Mikroserv IT Support", "The page could not be opened. Please try again.");
            }
        });
    }

    /// <summary>10 Dec 2026: the ITCC app page in its own window (Microsoft Edge's app mode: no address bar or tabs, so it looks like
    /// part of ITCC Support). False when Edge is not where Windows installs it; the caller then opens the default browser.</summary>
    private bool OpenAppWindow(Uri url)
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var edge = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (!File.Exists(edge)) continue;
            var psi = new ProcessStartInfo(edge) { UseShellExecute = false };
            psi.ArgumentList.Add($"--app={url.AbsoluteUri}");
            psi.ArgumentList.Add("--window-size=1100,760");
            psi.ArgumentList.Add("--no-first-run");
            Process.Start(psi)?.Dispose();
            return true;
        }
        return false;
    }

    private void ShowSupport()
    {
        if (_ui.IsDisposed) return;
        if (_support is null || _support.IsDisposed)
        {
            _support = new SupportForm(_me, _icon, RequestSupportAsync, OpenPage, RequestCloudAsync, OpenAssistant);
            if (_connection?.LastSupport is { } last) _support.ShowState(last);
            if (_cloud is { } cloud) _support.ShowCloud(cloud);
            _support.VisibleChanged += (_, _) => { if (_support is { Visible: true }) _cloudTimer.Start(); else _cloudTimer.Stop(); };
        }
        _support.Show();
        if (_support.WindowState == FormWindowState.Minimized) _support.WindowState = FormWindowState.Normal;
        _support.Activate();
        _support.BringToFront();
        var connection = _connection;
        if (connection is null) { _support.ShowError("ITCC is starting. Please try again in a moment."); return; }
        _support.ShowError(null);
        CheckCloud();
        _ = Task.Run(async () =>
        {
            try { await connection.RequestSupportAsync(SupportActions.Status, null, null, _stop.Token); }
            catch (HelperRequestException e) { if (!_ui.IsDisposed) _ui.BeginInvoke(() => _support?.ShowError(e.Message)); }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { _log.Write($"support status not read: {e.Message}"); }
        });
    }

    // 10 Dec 2026: how this PC stands (waiting for approval, Mikroserv cloud), read when the window opens and every 30 s while it is
    // shown, so it changes to the normal view once a technician approves the PC.
    private HelperMessage? _cloud;
    private readonly System.Windows.Forms.Timer _cloudTimer = new() { Interval = 30_000 };

    private void CheckCloud()
    {
        var connection = _connection;
        if (connection is null || !connection.AgentKnowsCloud) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var state = await connection.RequestCloudAsync(CloudActions.Status, null, null, null, _stop.Token);
                if (!_ui.IsDisposed) _ui.BeginInvoke(() => { _cloud = state; _support?.ShowCloud(state); });
            }
            catch (Exception e) when (e is HelperRequestException or OperationCanceledException or IOException or ObjectDisposedException) { _log.Write($"cloud status not read: {e.Message}"); }
        });
    }

    private Task<HelperMessage> RequestCloudAsync(string action, string? person, string? contact, string? note)
    {
        var connection = _connection ?? throw new HelperRequestException("ITCC is starting. Please try again in a moment.");
        return connection.RequestCloudAsync(action, person, contact, note, _stop.Token);
    }

    /// <summary>The Assistant for this PC on the server (the technician signs in with their own account there), in its own window.</summary>
    private void OpenAssistant()
    {
        var hello = _connection?.Hello;
        if (hello?.ServerUrl is null || hello.DeviceId is not { } id) { Toast("Mikroserv IT Support", "Please try again in a moment."); return; }
        var url = new Uri($"{hello.ServerUrl.TrimEnd('/')}/assistant/?device={id}");
        try
        {
            _log.Write("opening the Assistant for a technician");
            if (!OpenAppWindow(url)) Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _log.Write($"could not open the Assistant: {e.Message}");
            Toast("Mikroserv IT Support", "The page could not be opened. Please try again.");
        }
    }

    private Task<HelperMessage> RequestSupportAsync(string action, int? minutes, string? note)
    {
        var connection = _connection ?? throw new HelperRequestException("ITCC is starting. Please try again in a moment.");
        return connection.RequestSupportAsync(action, minutes, note, _stop.Token);
    }

    /// <summary>A support state from the agent (an answer or a change): the tray icon, its tooltip, the window and a balloon when it ended.</summary>
    private void SupportChanged(HelperMessage state)
    {
        var on = state.On == true;
        var was = _supportOn;
        _supportOn = on;
        _tray.Icon = on ? _iconOn : _icon;
        _tray.Text = on ? Cut($"Support is on (Mikroserv can help){Until(state.Until)}") : "Mikroserv IT Support";
        if (_support is { IsDisposed: false }) _support.ShowState(state);
        if (was == true && !on) _tray.ShowBalloonTip(10_000, "Remote support has ended", "Mikroserv can no longer work on this PC. Open Mikroserv IT Support to switch it on again.", ToolTipIcon.Info);
        else if (was == false && on && _support is not { Visible: true }) _tray.ShowBalloonTip(10_000, "Remote support is on", $"Mikroserv can help you now{Until(state.Until)}.", ToolTipIcon.Info);
    }

    private static string Until(string? iso) =>
        DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? $" until {t.ToLocalTime():HH:mm}" : "";

    // A tray tooltip is at most 127 characters.
    private static string Cut(string s) => s.Length > 120 ? s[..120] : s;

    private void About()
    {
        var hello = _connection?.Hello;
        var text = $"Mikroserv IT Support (ITCC)\r\n\r\nHelper version: {Program.Version}\r\n" +
            (hello is null ? "Agent: not connected yet\r\n" : $"Agent version: {hello.AgentVersion}\r\nDevice id: {hello.DeviceId}\r\nServer: {hello.ServerUrl}\r\n") +
            $"Signed in as: {_me.DisplayName ?? _me.Username} ({_me.Username})\r\nSession: {_me.SessionId}";
        MessageBox.Show(text, "About ITCC", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void Toast(string title, string text)
    {
        if (_ui.IsDisposed) return;
        _ui.BeginInvoke(() => _tray.ShowBalloonTip(10_000, title, text, ToolTipIcon.Info));
    }

    protected override void ExitThreadCore()
    {
        _stop.Cancel();
        _tray.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
            _openWait.Unregister(null);
            _openSupport.Dispose();
            if (_support is { IsDisposed: false }) { _support.AllowClose = true; _support.Dispose(); }
            _iconOn.Dispose();
            _cloudTimer.Dispose();
            _stop.Cancel();
            _tray.Visible = false;
            _tray.Dispose();
            _icon.Dispose();
            _ui.Dispose();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
