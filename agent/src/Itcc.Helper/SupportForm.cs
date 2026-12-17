// The ITCC Support window (10 Dec 2026, the owner: "a gui, like anydesk or similar, that the user can switch it on and off ... a
// professional looking one click button on the professional app that opens from start menu or taskbar or desktop"). Opened from
// the Start menu / desktop shortcut "ITCC Support" (itcc-helper.exe open, which signals the running helper), the tray icon's
// first item or a double-click on the tray icon. One big button switches support on (for 1..12 hours, with an optional "what do
// you need help with") or off; the state comes from the server through the agent (support_state) and follows a technician
// ending it or it running out. Closing the window only hides it: support stays as it is and the tray icon shows it.
// It runs nothing and opens nothing but the self-service pages the tray menu also opens. 10 Dec 2026 (the owner: "have also a chatbot
// on it same as the assistant online ... it must also show useful stats and info"): live numbers for this PC (LiveStats, every 2 s
// while the window is shown) and "Chat with IT & check my PC", which opens the ITCC app page (chat with the AI technician + the PC's
// health) in its own window.
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using Itcc.Shared.Helper;

namespace Itcc.Helper;

internal sealed class SupportForm : Form
{
    public static readonly Color Brand = Color.FromArgb(0x1F, 0x5F, 0xAF);
    private static readonly Color BrandDark = Color.FromArgb(0x17, 0x47, 0x84);
    private static readonly Color On = Color.FromArgb(0x1A, 0x7F, 0x37);
    private static readonly Color OnLight = Color.FromArgb(0xE6, 0xF4, 0xEA);
    private static readonly Color Off = Color.FromArgb(0x8C, 0x95, 0x9F);
    private static readonly Color Stop = Color.FromArgb(0xC2, 0x30, 0x30);
    private static readonly Color Text1 = Color.FromArgb(0x1F, 0x23, 0x28);
    private static readonly Color Text2 = Color.FromArgb(0x57, 0x60, 0x6A);
    private static readonly (string Text, int Minutes)[] Durations = [("1 hour", 60), ("2 hours", 120), ("4 hours", 240), ("8 hours", 480), ("12 hours", 720)];

    private readonly Func<string, int?, string?, Task<HelperMessage>> _request;
    private readonly Panel _statusCard = new();
    private readonly Label _status = new();
    private readonly Label _detail = new();
    private readonly Label _noteLabel = new();
    private readonly TextBox _note = new();
    private readonly Label _durationLabel = new();
    private readonly ComboBox _duration = new();
    private readonly Button _toggle = new();
    private readonly Label _error = new();
    private readonly Button _chat = new();
    private readonly Label[] _statValues = [new(), new(), new(), new()];
    private readonly LiveStats _live = new();
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 2000 };
    private readonly Font _statFont = new("Segoe UI Semibold", 11.5f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _title = new("Segoe UI Semibold", 15f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _subtitle = new("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _statusFont = new("Segoe UI Semibold", 16f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _body = new("Segoe UI", 9.75f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _button = new("Segoe UI Semibold", 12.5f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _small = new("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
    private HelperMessage? _state;
    private bool _busy;
    // 10 Dec 2026: a PC that waits for approval (the Mikroserv IT Support setup registers it without a code).
    private readonly Func<string, string?, string?, string?, Task<HelperMessage>>? _cloud;
    private readonly Panel _pending = new();
    private readonly Label _pendingText = new();
    private readonly Button _techSignIn = new();
    private readonly Button _joinCloud = new();
    private readonly TextBox _joinPerson = new();
    private readonly TextBox _joinContact = new();
    private readonly TextBox _joinNote = new();
    private readonly Button _joinSend = new();
    private readonly Label _joinError = new();
    private HelperMessage? _cloudState;
    private bool _joinBusy;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AllowClose { get; set; }

    public SupportForm(HelperIdentity me, Icon icon, Func<string, int?, string?, Task<HelperMessage>> request, Action<string> openPage,
        Func<string, string?, string?, string?, Task<HelperMessage>>? cloud = null, Action? openAssistant = null)
    {
        _request = request;
        _cloud = cloud;
        Text = "Mikroserv IT Support";
        Icon = icon;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(440, 724);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Font = _body;
        ShowInTaskbar = true;

        var header = new Panel { Dock = DockStyle.Top, Height = 92, BackColor = Brand };
        header.Paint += PaintHeader;

        const int left = 28, width = 384;
        _statusCard.SetBounds(left, 112, width, 112);
        _statusCard.BackColor = Color.FromArgb(0xF6, 0xF8, 0xFA);
        _statusCard.Paint += PaintStatusCard;
        _status.SetBounds(60, 16, width - 76, 34);
        _status.Font = _statusFont;
        _status.ForeColor = Text1;
        _status.BackColor = Color.Transparent;
        _detail.SetBounds(60, 52, width - 76, 54);
        _detail.ForeColor = Text2;
        _detail.BackColor = Color.Transparent;
        _statusCard.Controls.AddRange([_status, _detail]);

        // Live numbers: four tiles (processor, memory, Windows drive, up time).
        var stats = new TableLayoutPanel { ColumnCount = 4, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
        stats.SetBounds(left, 236, width, 58);
        for (var i = 0; i < 4; i++)
        {
            stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            var tile = new Panel { Dock = DockStyle.Fill, Margin = new Padding(i == 0 ? 0 : 3, 0, i == 3 ? 0 : 3, 0), BackColor = Color.FromArgb(0xF6, 0xF8, 0xFA) };
            var caption = new Label { Text = new[] { "Processor", "Memory", "Disk free", "On for" }[i], Font = _small, ForeColor = Text2, Dock = DockStyle.Top, Height = 20, Padding = new Padding(6, 4, 0, 0) };
            var value = _statValues[i];
            value.Font = _statFont; value.ForeColor = Text1; value.Dock = DockStyle.Fill; value.Padding = new Padding(5, 0, 0, 0); value.Text = "…";
            tile.Controls.AddRange([value, caption]);
            stats.Controls.Add(tile, i, 0);
        }
        _tick.Tick += (_, _) => ShowStats();

        var pc = new Label
        {
            Text = $"This computer: {Environment.MachineName}\r\nSigned in as: {me.DisplayName ?? me.Username}",
            ForeColor = Text2, AutoSize = false,
        };
        pc.SetBounds(left, 302, width, 36);

        _chat.Text = "💬  Chat with IT && check my PC";
        _chat.SetBounds(left, 342, width, 44);
        _chat.FlatStyle = FlatStyle.Flat;
        _chat.FlatAppearance.BorderColor = Brand;
        _chat.FlatAppearance.BorderSize = 1;
        _chat.BackColor = Color.White;
        _chat.ForeColor = Brand;
        _chat.Font = new Font("Segoe UI Semibold", 11f, FontStyle.Regular, GraphicsUnit.Point);
        _chat.Cursor = Cursors.Hand;
        _chat.Click += (_, _) => openPage("app");

        _noteLabel.Text = "What do you need help with? (optional)";
        _noteLabel.ForeColor = Text1;
        _noteLabel.SetBounds(left, 402, width, 20);
        _note.Multiline = true;
        _note.MaxLength = SupportActions.MaxNote;
        _note.ScrollBars = ScrollBars.None;
        _note.SetBounds(left, 424, width, 48);
        _note.PlaceholderText = "e.g. Outlook does not open";

        _durationLabel.Text = "Keep support on for";
        _durationLabel.ForeColor = Text1;
        _durationLabel.SetBounds(left, 486, 160, 24);
        _durationLabel.TextAlign = ContentAlignment.MiddleLeft;
        _duration.DropDownStyle = ComboBoxStyle.DropDownList;
        _duration.Items.AddRange([.. Durations.Select(d => (object)d.Text)]);
        _duration.SelectedIndex = 2;
        _duration.SetBounds(left + 170, 484, width - 170, 28);

        _toggle.SetBounds(left, 528, width, 56);
        _toggle.FlatStyle = FlatStyle.Flat;
        _toggle.FlatAppearance.BorderSize = 0;
        _toggle.Font = _button;
        _toggle.ForeColor = Color.White;
        _toggle.Cursor = Cursors.Hand;
        _toggle.Click += async (_, _) => await ToggleAsync();

        _error.SetBounds(left, 590, width, 34);
        _error.ForeColor = Stop;
        _error.Visible = false;

        var links = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.Transparent };
        links.SetBounds(left - 3, 628, width + 6, 26);
        foreach (var (text, page) in new[] { ("Report a problem", "help"), ("Install an app", "install"), ("My PC", "device") })
        {
            var link = new LinkLabel { Text = text, AutoSize = true, LinkColor = Brand, ActiveLinkColor = BrandDark, Margin = new Padding(3, 3, 18, 3) };
            link.LinkClicked += (_, _) => openPage(page);
            links.Controls.Add(link);
        }
        if (openAssistant is not null)
        {
            // A technician at this PC: the same Assistant as the control panel, for this computer (they sign in with their own account).
            var tech = new LinkLabel { Text = "Technician", AutoSize = true, LinkColor = Brand, ActiveLinkColor = BrandDark, Margin = new Padding(3, 3, 3, 3) };
            tech.LinkClicked += (_, _) => openAssistant();
            links.Controls.Add(tech);
        }

        // Waiting for approval: what the technician at the PC can do, and "Add this computer to Mikroserv cloud" for a local-only PC.
        _pending.SetBounds(left, 342, width, 300);
        _pending.Visible = false;
        _pendingText.SetBounds(0, 0, width, 58);
        _pendingText.ForeColor = Text2;
        _pendingText.Text = "A technician can sign in here with their own account to approve this computer and use the Assistant on it, exactly as in the control panel.";
        StyleButton(_techSignIn, "🔑  Technician sign-in", filled: true);
        _techSignIn.SetBounds(0, 62, width, 48);
        _techSignIn.Click += (_, _) => openAssistant?.Invoke();
        _techSignIn.Enabled = openAssistant is not null;
        StyleButton(_joinCloud, "☁  Add this computer to Mikroserv cloud", filled: false);
        _joinCloud.SetBounds(0, 120, width, 44);
        _joinCloud.Click += (_, _) => ShowJoinFields(true);
        var y = 120;
        foreach (var (box, hint) in new[] { (_joinPerson, "Your name"), (_joinContact, "Phone or email"), (_joinNote, "Anything we should know (optional)") })
        {
            box.SetBounds(0, y, width, 26);
            box.PlaceholderText = hint;
            box.MaxLength = box == _joinNote ? SupportActions.MaxNote : CloudActions.MaxField;
            box.Visible = false;
            y += 32;
        }
        StyleButton(_joinSend, "Send request", filled: true);
        _joinSend.SetBounds(0, y + 2, width, 40);
        _joinSend.Visible = false;
        _joinSend.Click += async (_, _) => await JoinAsync();
        _joinError.SetBounds(0, y + 46, width, 34);
        _joinError.ForeColor = Stop;
        _joinError.Visible = false;
        _pending.Controls.AddRange([_pendingText, _techSignIn, _joinCloud, _joinPerson, _joinContact, _joinNote, _joinSend, _joinError]);

        var footer = new Label
        {
            Text = "While support is on, Mikroserv technicians can work on this PC. Everything they do is recorded. You can switch it off at any time.",
            ForeColor = Text2, Font = _small, AutoSize = false,
        };
        footer.SetBounds(left, 660, width, 52);

        Controls.AddRange([header, _statusCard, stats, pc, _chat, _noteLabel, _note, _durationLabel, _duration, _toggle, _error, links, footer, _pending]);
        _pending.BringToFront();
        AcceptButton = _toggle;
        ShowState(null);
    }

    private void StyleButton(Button b, string text, bool filled)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Brand;
        b.FlatAppearance.BorderSize = filled ? 0 : 1;
        b.BackColor = filled ? Brand : Color.White;
        b.ForeColor = filled ? Color.White : Brand;
        b.Font = new Font("Segoe UI Semibold", 11f, FontStyle.Regular, GraphicsUnit.Point);
        b.Cursor = Cursors.Hand;
    }

    private bool Waiting => _cloudState?.DeviceStatus is "pending" or "blocked";

    /// <summary>How this PC stands (cloud_state; null = not known or an older agent). Call on the UI thread.</summary>
    public void ShowCloud(HelperMessage? cloud)
    {
        _cloudState = cloud;
        var waiting = Waiting;
        _pending.Visible = waiting;
        _chat.Visible = !waiting;
        var joined = cloud?.Cloud == true;
        _joinCloud.Visible = waiting && !joined && !_joinPerson.Visible;
        if (joined) ShowJoinFields(false);
        _pendingText.Text = cloud?.DeviceStatus == "blocked"
            ? "This computer was blocked. Please contact Mikroserv."
            : (joined ? "✔ This computer asked to join Mikroserv cloud: Mikroserv is reviewing it.\r\n" : "")
              + "A technician can sign in here with their own account to approve this computer and use the Assistant on it, exactly as in the control panel.";
        _pendingText.Height = joined ? 76 : 58;
        ShowState(_state);
    }

    private void ShowJoinFields(bool show)
    {
        _joinPerson.Visible = _joinContact.Visible = _joinNote.Visible = _joinSend.Visible = show;
        _joinCloud.Visible = !show && Waiting && _cloudState?.Cloud != true;
        if (show) _joinPerson.Focus();
    }

    private async Task JoinAsync()
    {
        if (_joinBusy || _cloud is null) return;
        if (string.IsNullOrWhiteSpace(_joinPerson.Text) || string.IsNullOrWhiteSpace(_joinContact.Text))
        {
            _joinError.Text = "Please give your name and a phone number or email.";
            _joinError.Visible = true;
            return;
        }
        _joinBusy = true;
        _joinSend.Text = "Please wait…";
        _joinSend.Enabled = false;
        _joinError.Visible = false;
        try
        {
            var answer = await _cloud(CloudActions.Join, _joinPerson.Text, _joinContact.Text, _joinNote.Text);
            ShowJoinFields(false);
            ShowCloud(answer);
        }
        catch (HelperRequestException e)
        {
            _joinError.Text = e.Message;
            _joinError.Visible = true;
        }
        finally
        {
            _joinBusy = false;
            _joinSend.Text = "Send request";
            _joinSend.Enabled = true;
        }
    }

    /// <summary>Shows the state (null = not known yet). Call on the UI thread.</summary>
    public void ShowState(HelperMessage? state)
    {
        if (Waiting)
        {
            _state = state;
            _status.Text = _cloudState!.DeviceStatus == "blocked" ? "Computer blocked" : "Waiting for approval";
            _detail.Text = "This computer is registered with Mikroserv. Nobody can work on it until a technician approves it.";
            _noteLabel.Visible = _note.Visible = _durationLabel.Visible = _duration.Visible = _toggle.Visible = false;
            _statusCard.BackColor = Color.FromArgb(0xFF, 0xF8, 0xE5);
            _statusCard.Invalidate();
            return;
        }
        _toggle.Visible = true;
        _state = state;
        var on = state?.On == true;
        _status.Text = state is null ? "Checking…" : on ? "Support is ON" : "Support is off";
        _detail.Text = state is null ? "Asking the ITCC server whether support is on."
            : on ? $"Mikroserv can help you now, until {When(state.Until)}.{(state.By is { Length: > 0 } by ? $" Switched on by {by}." : "")}{(state.Note is { Length: > 0 } note ? $"\r\n\"{note}\"" : "")}"
            : "Need help? Click the button below. A Mikroserv technician can then work on this PC.";
        _noteLabel.Visible = _note.Visible = _durationLabel.Visible = _duration.Visible = !on;
        _toggle.Text = _busy ? "Please wait…" : on ? "Turn off support" : "Turn on support";
        _toggle.BackColor = on ? Stop : On;
        _toggle.Enabled = !_busy && state is not null;
        _statusCard.BackColor = on ? OnLight : Color.FromArgb(0xF6, 0xF8, 0xFA);
        _statusCard.Invalidate();
    }

    private void ShowStats()
    {
        var x = _live.Read();
        _statValues[0].Text = x.CpuPercent is { } cpu ? $"{cpu:0} %" : "…";
        _statValues[1].Text = x.MemoryPercent is { } mem ? $"{mem:0} %" : "—";
        _statValues[2].Text = x.DiskFreeGb is { } free ? $"{LiveStats.Gb(free)} GB" : "—";
        _statValues[3].Text = LiveStats.Uptime(x.Uptime);
        _statValues[1].ForeColor = x.MemoryPercent > 90 ? Stop : Text1;
        _statValues[2].ForeColor = x.DiskFreeGb is { } f && x.DiskTotalGb is { } t && t > 0 && (f < 5 || f / t < 0.1) ? Stop : Text1;
        _statValues[3].ForeColor = x.Uptime.TotalDays > 14 ? Stop : Text1;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // Read only while someone can see it.
        if (Visible) { ShowStats(); _tick.Start(); } else _tick.Stop();
    }

    public void ShowError(string? text)
    {
        _error.Text = text ?? "";
        _error.Visible = !string.IsNullOrEmpty(text);
    }

    private async Task ToggleAsync()
    {
        if (_busy || _state is null) return;
        var turnOn = _state.On != true;
        _busy = true;
        ShowError(null);
        ShowState(_state);
        try
        {
            var minutes = Durations[Math.Clamp(_duration.SelectedIndex, 0, Durations.Length - 1)].Minutes;
            var answer = await _request(turnOn ? SupportActions.On : SupportActions.Off, turnOn ? minutes : null, turnOn ? _note.Text : null);
            _busy = false;
            if (turnOn) _note.Text = "";
            ShowState(answer);
        }
        catch (HelperRequestException e)
        {
            _busy = false;
            ShowState(_state);
            ShowError(e.Message);
        }
    }

    /// <summary>"15:30", or "Fri 10 Dec 15:30" when it is not today (the PC's own time zone).</summary>
    private static string When(string? iso)
    {
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return "later today";
        var local = t.ToLocalTime();
        return local.Date == DateTime.Now.Date ? local.ToString("HH:mm", CultureInfo.CurrentCulture) : local.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture);
    }

    private void PaintHeader(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var scale = DeviceDpi / 96f;
        var logo = new RectangleF(28 * scale, 22 * scale, 48 * scale, 48 * scale);
        using (var path = TrayIcon.Rounded(logo, 11 * scale))
        using (var white = new SolidBrush(Color.White))
            g.FillPath(white, path);
        using (var logoFont = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Point))
        using (var brand = new SolidBrush(Brand))
        using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString("M", logoFont, brand, logo, center);
        using var whiteText = new SolidBrush(Color.White);
        using var soft = new SolidBrush(Color.FromArgb(0xD6, 0xE4, 0xF5));
        g.DrawString("Mikroserv IT Support", _title, whiteText, 92 * scale, 20 * scale);
        g.DrawString("Remote help · chat · PC health", _subtitle, soft, 94 * scale, 52 * scale);
    }

    private void PaintStatusCard(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var scale = DeviceDpi / 96f;
        var on = _state?.On == true;
        var dot = new RectangleF(20 * scale, 24 * scale, 22 * scale, 22 * scale);
        if (on)
        {
            using var halo = new SolidBrush(Color.FromArgb(60, On));
            g.FillEllipse(halo, RectangleF.Inflate(dot, 5 * scale, 5 * scale));
        }
        using var fill = new SolidBrush(on ? On : Off);
        g.FillEllipse(fill, dot);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The window only hides: support stays as it is (the tray icon shows it) until the user or a technician switches it.
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _title.Dispose(); _subtitle.Dispose(); _statusFont.Dispose(); _body.Dispose(); _button.Dispose(); _small.Dispose(); _statFont.Dispose();
            _tick.Dispose(); _chat.Font.Dispose();
        }
        base.Dispose(disposing);
    }
}
