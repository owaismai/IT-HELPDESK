// The Mikroserv IT Support setup wizard: Welcome, Licence, This computer (add it to Mikroserv cloud, or local support only), Ready,
// Installing (progress and the step list) and Finish ("Open Mikroserv IT Support", ticked). A left band lists the pages, as installers
// people know do; the engine (SetupEngine) does the work.
using System;
using System.Drawing;
using System.Linq;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Itcc.Setup;

internal sealed class SetupWizard : Form
{
    public static readonly Color Brand = Color.FromArgb(0x1F, 0x5F, 0xAF);
    private static readonly Color BrandDark = Color.FromArgb(0x0F, 0x2E, 0x5A);
    private static readonly Color Ok = Color.FromArgb(0x1A, 0x7F, 0x37);
    private static readonly Color Bad = Color.FromArgb(0xC2, 0x30, 0x30);
    private static readonly Color Text1 = Color.FromArgb(0x1F, 0x23, 0x28);
    private static readonly Color Text2 = Color.FromArgb(0x57, 0x60, 0x6A);
    private static readonly string[] PageNames = { "Welcome", "Licence", "This computer", "Ready", "Installing", "Finish" };
    private const int Side = 210, W = 760, H = 520;

    private readonly string _server;
    private readonly Panel _band = new();
    private readonly Panel _content = new();
    private readonly Label _heading = new();
    private readonly Label _sub = new();
    private readonly Button _back = new(), _next = new(), _cancel = new();
    private readonly Panel[] _pages = new Panel[6];
    private int _page;
    private bool _installing, _done;
    private readonly CancellationTokenSource _stop = new();

    // Licence
    private readonly CheckBox _agree = new();
    // This computer
    private readonly RadioButton _cloud = new(), _local = new();
    private readonly TextBox _pcName = new(), _person = new(), _company = new(), _contact = new(), _note = new();
    private readonly Label _formError = new();
    // Ready
    private readonly Label _summary = new();
    // Installing
    private readonly ProgressBar _bar = new();
    private readonly Label _now = new();
    private readonly Label[] _stepLabels = new Label[SetupEngine.Steps.Length];
    private readonly Label _failure = new();
    // Finish
    private readonly Label _finishText = new();
    private readonly CheckBox _openApp = new();

    private readonly Font _h1 = new("Segoe UI Semibold", 17f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _body = new("Segoe UI", 9.75f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _bold = new("Segoe UI Semibold", 9.75f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _small = new("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);

    public SetupWizard(string server, Icon? icon)
    {
        _server = server;
        Text = "Mikroserv IT Support Setup";
        if (icon is not null) Icon = icon;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        ClientSize = new Size(W, H);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Font = _body;

        _band.SetBounds(0, 0, Side, H);
        _band.Paint += PaintBand;
        _content.SetBounds(Side, 0, W - Side, H - 64);
        _heading.SetBounds(36, 30, W - Side - 72, 40);
        _heading.Font = _h1; _heading.ForeColor = Text1;
        _sub.SetBounds(38, 72, W - Side - 76, 44);
        _sub.ForeColor = Text2;
        _content.Controls.AddRange(new Control[] { _heading, _sub });

        var bar = new Panel { BackColor = Color.FromArgb(0xF3, 0xF5, 0xF8) };
        bar.SetBounds(Side, H - 64, W - Side, 64);
        bar.Paint += (_, e) => { using var p = new Pen(Color.FromArgb(0xE1, 0xE4, 0xE8)); e.Graphics.DrawLine(p, 0, 0, bar.Width, 0); };
        Button(_back, "< Back", 0); Button(_next, "Next >", 1); Button(_cancel, "Cancel", 2);
        var bw = 104;
        _cancel.SetBounds(W - Side - 24 - bw, 16, bw, 32);
        _next.SetBounds(W - Side - 24 - bw * 2 - 10, 16, bw, 32);
        _back.SetBounds(W - Side - 24 - bw * 3 - 16, 16, bw, 32);
        bar.Controls.AddRange(new Control[] { _back, _next, _cancel });
        _back.Click += (_, _) => Go(_page - 1);
        _next.Click += async (_, _) => await NextAsync();
        _cancel.Click += (_, _) => Close();

        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i] = new Panel { Visible = false, BackColor = Color.White };
            _pages[i].SetBounds(36, 124, W - Side - 72, H - 64 - 136);
            _content.Controls.Add(_pages[i]);
        }
        BuildWelcome(_pages[0]); BuildLicence(_pages[1]); BuildComputer(_pages[2]); BuildReady(_pages[3]); BuildInstalling(_pages[4]); BuildFinish(_pages[5]);

        Controls.AddRange(new Control[] { _content, _band, bar });
        AcceptButton = _next;
        Go(0);
    }

    private void Button(Button b, string text, int kind)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = kind == 1 ? 0 : 1;
        b.FlatAppearance.BorderColor = Color.FromArgb(0xC8, 0xCD, 0xD3);
        b.BackColor = kind == 1 ? Brand : Color.White;
        b.ForeColor = kind == 1 ? Color.White : Text1;
        b.Font = kind == 1 ? _bold : _body;
        b.Cursor = Cursors.Hand;
    }

    private Label Para(Panel p, string text, int y, int h, Font? font = null, Color? color = null)
    {
        var l = new Label { Text = text, AutoSize = false, ForeColor = color ?? Text1, Font = font ?? _body };
        l.SetBounds(0, y, p.Width, h);
        p.Controls.Add(l);
        return l;
    }

    // ---- pages ----------------------------------------------------------------------------------------------------------------

    private void BuildWelcome(Panel p)
    {
        Para(p, "This installs Mikroserv IT Support on this computer. With it you can:", 0, 24);
        var y = 30;
        foreach (var line in new[]
        {
            "💬  Chat with Mikroserv IT and our AI technician about a problem",
            "🩺  See your computer's health: disk, memory, antivirus, updates",
            "🔌  Switch on remote help with one click, and off again when you want",
            "🛠  Let a Mikroserv technician fix things safely, with everything recorded",
        })
        {
            Para(p, line, y, 26);
            y += 28;
        }
        Para(p, "It takes about a minute and needs an internet connection. Click Next to continue.", y + 14, 40, color: Text2);
    }

    private void BuildLicence(Panel p)
    {
        var box = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(0xF6, 0xF8, 0xFA), BorderStyle = BorderStyle.FixedSingle,
            Text = string.Join("\r\n\r\n", new[]
            {
                "MIKROSERV IT SUPPORT: TERMS OF USE",
                "1. What it does. Mikroserv IT Support runs on this computer as a Windows service. It reports the computer's health (hardware, " +
                "Windows version, disk space, installed programs, updates and security settings) to Mikroserv so that we can support it.",
                "2. Your control. A Mikroserv technician can work on this computer only after it is approved, and while support is switched on " +
                "where your organisation requires that. Changes that affect you ask your permission on screen first. You can switch support off at any time.",
                "3. Records. Everything a technician or the AI technician does on this computer is recorded with who did it and when.",
                "4. Your information. Mikroserv uses the information only to support this computer. It is not sold or shared with others.",
                "5. Removing it. You can remove Mikroserv IT Support at any time from Settings > Apps.",
                "By clicking \"I agree\" you confirm that you may install software on this computer.",
            }),
        };
        box.SetBounds(0, 0, p.Width, p.Height - 44);
        p.Controls.Add(box);
        _agree.Text = "I agree to these terms";
        _agree.SetBounds(0, p.Height - 34, p.Width, 26);
        _agree.CheckedChanged += (_, _) => Buttons();
        p.Controls.Add(_agree);
    }

    private void BuildComputer(Panel p)
    {
        _cloud.Text = "Add this computer to Mikroserv cloud (recommended)";
        _cloud.Font = _bold;
        _cloud.Checked = true;
        _cloud.SetBounds(0, 0, p.Width, 24);
        var cloudHelp = Para(p, "Mikroserv is told and approves it, so we can support it from our control centre.", 24, 20, _small, Text2);
        cloudHelp.Left = 18;
        _local.Text = "Local support only (a technician approves it at this computer)";
        _local.SetBounds(0, 46, p.Width, 24);
        _cloud.CheckedChanged += (_, _) => { ShowFields(); _formError.Visible = false; };
        p.Controls.AddRange(new Control[] { _cloud, _local });

        var y = 80;
        void Field(string label, TextBox box, string hint, int max, int h = 24)
        {
            var l = Para(p, label, y + 3, 20, _small, Text2);
            l.Width = 150;
            box.SetBounds(150, y, p.Width - 150, h);
            box.MaxLength = max;
            box.Font = _body;
            p.Controls.Add(box);
            if (hint.Length > 0) SetHint(box, hint); // no made-up example names in the boxes (owner, 16 Dec 2026)
            y += h + 8;
        }
        Field("Name for this computer", _pcName, Environment.MachineName, 80);
        _pcName.Text = Environment.MachineName;
        Field("Your name *", _person, "", 80);
        Field("Company", _company, "", 80);
        Field("Phone or email *", _contact, "so Mikroserv can reach you", 80);
        _note.Multiline = true;
        Field("Anything we should know", _note, "optional", 300, 40);
        _formError.SetBounds(150, y, p.Width - 150, 20);
        _formError.ForeColor = Bad;
        _formError.Visible = false;
        p.Controls.Add(_formError);
    }

    private static void SetHint(TextBox box, string hint)
    {
        // .NET Framework's TextBox has no PlaceholderText: the Windows cue banner (EM_SETCUEBANNER) does the same.
        box.HandleCreated += (_, _) => { if (!box.Multiline) NativeMethods.SendMessage(box.Handle, 0x1501, (IntPtr)1, hint); };
    }

    private void ShowFields()
    {
        var cloud = _cloud.Checked;
        _person.Enabled = _company.Enabled = _contact.Enabled = _note.Enabled = cloud;
    }

    private void BuildReady(Panel p)
    {
        _summary.SetBounds(0, 0, p.Width, p.Height);
        _summary.ForeColor = Text1;
        p.Controls.Add(_summary);
    }

    private void BuildInstalling(Panel p)
    {
        _bar.SetBounds(0, 0, p.Width, 18);
        _bar.Maximum = 100;
        _now.SetBounds(0, 24, p.Width, 22);
        _now.ForeColor = Text2;
        p.Controls.AddRange(new Control[] { _bar, _now });
        for (var i = 0; i < _stepLabels.Length; i++)
        {
            _stepLabels[i] = Para(p, "○   " + SetupEngine.Steps[i], 56 + i * 24, 22, _body, Text2);
        }
        _failure.SetBounds(0, 56 + _stepLabels.Length * 24 + 4, p.Width, 60);
        _failure.ForeColor = Bad;
        _failure.Visible = false;
        p.Controls.Add(_failure);
    }

    private void BuildFinish(Panel p)
    {
        _finishText.SetBounds(0, 0, p.Width, 120);
        _finishText.ForeColor = Text1;
        _openApp.Text = "Open Mikroserv IT Support now";
        _openApp.Checked = true;
        _openApp.Font = _bold;
        _openApp.SetBounds(0, 132, p.Width, 26);
        p.Controls.AddRange(new Control[] { _finishText, _openApp });
    }

    // ---- flow -------------------------------------------------------------------------------------------------------------------

    private void Go(int page)
    {
        if (page < 0 || page >= _pages.Length) return;
        _page = page;
        for (var i = 0; i < _pages.Length; i++) _pages[i].Visible = i == page;
        (_heading.Text, _sub.Text) = page switch
        {
            0 => ("Welcome to Mikroserv IT Support", "Fast, friendly IT support for this computer, from Mikroserv."),
            1 => ("Licence agreement", "Please read the terms below."),
            2 => ("This computer", "Choose how Mikroserv supports this computer. Nothing can be done on it until it is approved."),
            3 => ("Ready to install", "Setup has everything it needs."),
            4 => ("Installing Mikroserv IT Support", "Please wait while setup installs Mikroserv IT Support."),
            _ => ("Mikroserv IT Support is ready", ""),
        };
        if (page == 3) _summary.Text = Summary();
        Buttons();
        _band.Invalidate();
    }

    private void Buttons()
    {
        _back.Visible = _page is 1 or 2 or 3;
        _next.Text = _page switch { 3 => "Install", 5 => "Finish", _ => "Next >" };
        _next.Enabled = _page switch { 1 => _agree.Checked, 4 => false, _ => true };
        _next.Visible = _page != 4;              // a disabled flat button looks like an enabled one: none while installing
        _cancel.Enabled = !_installing && _page != 5;
        _cancel.Visible = _page is not (4 or 5);
    }

    private string Summary()
    {
        var who = new[] { _person.Text, _company.Text, _contact.Text }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        return $"Install to:\r\n    {SetupEngine.ProgramDir}\r\n\r\n" +
               $"This computer:\r\n    {(_pcName.Text.Trim().Length > 0 ? _pcName.Text.Trim() : Environment.MachineName)}\r\n\r\n" +
               (_cloud.Checked
                   ? $"Mikroserv cloud:\r\n    Ask to add it{(who.Length > 0 ? $" (from {string.Join(", ", who)})" : "")}. Mikroserv approves it.\r\n\r\n"
                   : "Local support only:\r\n    A technician approves it at this computer.\r\n\r\n") +
               $"Server:\r\n    {new Uri(_server).Host}\r\n\r\nClick Install to continue.";
    }

    private async Task NextAsync()
    {
        switch (_page)
        {
            case 2:
                if (_cloud.Checked && (string.IsNullOrWhiteSpace(_person.Text) || string.IsNullOrWhiteSpace(_contact.Text)))
                {
                    _formError.Text = "Please give your name and a phone number or email.";
                    _formError.Visible = true;
                    return;
                }
                _formError.Visible = false;
                Go(3);
                return;
            case 3:
                Go(4);
                await InstallAsync();
                return;
            case 5:
                if (_openApp.Checked && _done) SetupEngine.OpenApp();
                Close();
                return;
            default:
                Go(_page + 1);
                return;
        }
    }

    private async Task InstallAsync()
    {
        _installing = true;
        Buttons();
        var choices = new SetupChoices
        {
            Cloud = _cloud.Checked, PcName = _pcName.Text, Person = _cloud.Checked ? _person.Text : null, Company = _cloud.Checked ? _company.Text : null,
            Contact = _cloud.Checked ? _contact.Text : null, Note = _cloud.Checked ? _note.Text : null,
        };
        var engine = new SetupEngine(_server, p => BeginInvoke(new Action(() => ShowProgress(p))));
        try
        {
            await Task.Run(() => engine.RunAsync(choices, _stop.Token));
            _done = true;
            _finishText.Text = $"Mikroserv IT Support {engine.InstalledVersion} is installed on this computer.\r\n\r\n" +
                (engine.DeviceStatus == "active"
                    ? "This computer is approved: you can use every part of the app now."
                    : engine.WasRegistered ? "This computer was registered before and keeps its registration."
                    : choices.Cloud ? "Mikroserv has been asked to add it to Mikroserv cloud. Until it is approved, a technician can sign in from the app on this computer to approve it."
                    : "A technician can sign in from the app on this computer to approve it.") +
                "\r\n\r\nYou find it in the Start menu as \"Mikroserv IT Support\" and next to the clock.";
            _installing = false;
            Go(5);
        }
        catch (Exception e) when (e is SetupException or System.IO.IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            _installing = false;
            _failure.Text = "Setup could not finish: " + e.Message;
            _failure.Visible = true;
            _now.Text = "Setup stopped.";
            _next.Text = "Try again";
            _next.Enabled = true;
            _next.Visible = true;
            _cancel.Enabled = true;
            _cancel.Visible = true;
            _page = 3;                           // "Try again" runs the install again
            _back.Visible = false;
        }
    }

    private void ShowProgress(SetupProgress p)
    {
        for (var i = 0; i < _stepLabels.Length; i++)
        {
            var done = i < p.Step || (i == p.Step && p.Percent >= 100);
            _stepLabels[i].Text = (done ? "✔   " : i == p.Step ? "➜   " : "○   ") + SetupEngine.Steps[i];
            _stepLabels[i].ForeColor = done ? Ok : i == p.Step ? Text1 : Text2;
            _stepLabels[i].Font = i == p.Step && !done ? _bold : _body;
        }
        _bar.Value = Math.Max(0, Math.Min(100, (p.Step * 100 + Math.Min(p.Percent, 100)) / SetupEngine.Steps.Length));
        _now.Text = p.Text;
        _failure.Visible = false;
    }

    /// <summary>Testing only (/screenshots=DIR): each page drawn to a PNG, without installing anything.</summary>
    public void SaveScreens(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        // Shown off-screen first: a form that was never shown has no window handles, and DrawToBitmap then draws nothing (blank pages
        // on the test PC, 11 Dec 2026).
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-20000, -20000);
        ShowInTaskbar = false;
        Show();
        Application.DoEvents();
        _agree.Checked = true;
        _person.Text = "Ayesha Patel"; _company.Text = "Bemprop"; _contact.Text = "082 000 0000";
        for (var i = 0; i < _pages.Length; i++)
        {
            if (i == 4) ShowProgress(new SetupProgress(3, 50, "Copying the programs…"));
            if (i == 5) _finishText.Text = $"Mikroserv IT Support {Application.ProductVersion.Split('+')[0]} is installed on this computer.\r\n\r\nMikroserv has been asked to add it to Mikroserv cloud.";
            Go(i);
            Refresh();
            Application.DoEvents();
            using var bmp = new Bitmap(Width, Height);
            DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
            bmp.Save(System.IO.Path.Combine(dir, $"page{i + 1}.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    private void PaintBand(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var r = _band.ClientRectangle;
        using (var fill = new LinearGradientBrush(r, Brand, BrandDark, LinearGradientMode.Vertical)) g.FillRectangle(fill, r);
        var s = DeviceDpi / 96f;
        var logo = new RectangleF(24 * s, 28 * s, 44 * s, 44 * s);
        using (var path = Rounded(logo, 10 * s))
        using (var white = new SolidBrush(Color.White))
            g.FillPath(white, path);
        using (var logoFont = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Point))
        using (var brand = new SolidBrush(Brand))
        using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString("M", logoFont, brand, logo, center);
        using var whiteText = new SolidBrush(Color.White);
        using var soft = new SolidBrush(Color.FromArgb(0xB9, 0xCC, 0xE6));
        using var name = new Font("Segoe UI Semibold", 13f, FontStyle.Regular, GraphicsUnit.Point);
        g.DrawString("Mikroserv", name, whiteText, 76 * s, 28 * s);
        g.DrawString("IT Support", _body, soft, 77 * s, 52 * s);
        for (var i = 0; i < PageNames.Length; i++)
        {
            var y = (120 + i * 34) * s;
            var current = i == _page;
            var past = i < _page;
            using var dot = new SolidBrush(current ? Color.White : past ? Color.FromArgb(0x8F, 0xD1, 0xA0) : Color.FromArgb(0x6F, 0x8F, 0xBF));
            g.FillEllipse(dot, 26 * s, y + 5 * s, 10 * s, 10 * s);
            using var font = new Font("Segoe UI" + (current ? " Semibold" : ""), 10f, FontStyle.Regular, GraphicsUnit.Point);
            g.DrawString(PageNames[i], font, current ? whiteText : soft, 46 * s, y);
        }
        g.DrawString("mikroserv.co.za", _small, soft, 26 * s, (H - 34) * s);
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_installing) { e.Cancel = true; return; }
        if (!_done && _page < 4 && e.CloseReason == CloseReason.UserClosing &&
            MessageBox.Show(this, "Are you sure you want to cancel Mikroserv IT Support Setup?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _h1.Dispose(); _body.Dispose(); _bold.Dispose(); _small.Dispose(); _stop.Dispose(); }
        base.Dispose(disposing);
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
}
