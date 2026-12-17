// The consent dialog (planning/03 6.4, 08 11.6): always on top, the job's title and plain-English text, "Allow" and
// "Not now", and a countdown from timeout_s. The default is "Not now": Enter, Escape and closing the window all answer
// Not now, and when the countdown reaches zero the answer is "timeout". Allow is the only way to say yes.
using System.Diagnostics;
using System.Globalization;
using Itcc.Shared.Helper;

namespace Itcc.Helper;

internal sealed class ConsentForm : Form
{
    private readonly Label _countdown;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly TimeSpan _timeout;

    /// <summary>allow, deny (Not now or closed) or timeout.</summary>
    public string Answer { get; private set; } = ConsentAnswers.Deny;

    public ConsentForm(string title, string text, TimeSpan timeout)
    {
        _timeout = timeout;
        Text = title;
        TopMost = true;
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? Control.DefaultFont;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
        var heading = new Label { Text = title, AutoSize = true, MaximumSize = new Size(480, 0), Font = new Font(Font.FontFamily, Font.Size * 1.3f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 12) };
        var body = new Label { Text = text, AutoSize = true, MaximumSize = new Size(480, 0), Margin = new Padding(0, 0, 0, 12) };
        _countdown = new Label { AutoSize = true, MaximumSize = new Size(480, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 12) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
        var notNow = new Button { Text = "Not now", AutoSize = true, MinimumSize = new Size(100, 0), DialogResult = DialogResult.Cancel };
        var allow = new Button { Text = "Allow", AutoSize = true, MinimumSize = new Size(100, 0) };
        notNow.Click += (_, _) => Finish(ConsentAnswers.Deny);
        allow.Click += (_, _) => Finish(ConsentAnswers.Allow);
        buttons.Controls.Add(notNow);
        buttons.Controls.Add(allow);
        layout.Controls.Add(heading);
        layout.Controls.Add(body);
        layout.Controls.Add(_countdown);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = notNow;
        CancelButton = notNow;
        ActiveControl = notNow;

        _timer.Tick += (_, _) => Tick();
        Shown += (_, _) => { Activate(); _timer.Start(); };
        Tick();
    }

    private void Tick()
    {
        var left = _timeout - _watch.Elapsed;
        if (left <= TimeSpan.Zero)
        {
            Finish(ConsentAnswers.Timeout);
            return;
        }
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        _countdown.Text = string.Create(CultureInfo.InvariantCulture,
            $"If you do nothing, this closes in {seconds / 60}:{seconds % 60:00} and nothing is changed.");
    }

    private void Finish(string answer)
    {
        if (IsDisposed) return;
        Answer = answer;
        _timer.Stop();
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
