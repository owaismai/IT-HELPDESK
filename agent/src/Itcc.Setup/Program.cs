// mikroserv-setup.exe: no arguments = the setup wizard; /uninstall = remove Mikroserv IT Support (what Settings > Apps runs; the copy in
// Program Files first copies itself to the temp folder so it can delete its own folder); /server=https://... = install from another
// server (testing only; the default is the one baked in at build time).
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Itcc.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var server = args.Select(a => a.StartsWith("/server=", StringComparison.OrdinalIgnoreCase) ? a.Substring(8) : null).FirstOrDefault(a => a is not null)
            ?? typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MikroservServer")?.Value
            ?? "https://itcc.vcom.co.za";
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            MessageBox.Show($"'{server}' is not a server address.", "Mikroserv IT Support Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }
        Icon? icon = null;
        try { icon = Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule!.FileName); } catch (Exception) { }
        if (args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase))) return Uninstall(args, icon);
        if (Arg(args, "/screenshots=") is { } shots)
        {
            using var w = new SetupWizard(server, icon);
            w.SaveScreens(shots);
            return 0;
        }
        if (args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase))) return Quiet(args, server);
        Application.Run(new SetupWizard(server, icon));
        return 0;
    }

    private static string? Arg(string[] args, string prefix) =>
        args.Where(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(a => a.Substring(prefix.Length)).FirstOrDefault();

    /// <summary>
    /// /quiet: no window (a technician's or a deployment tool's run): /local = local support only (default: ask to join Mikroserv cloud),
    /// /name= /person= /company= /contact= /note=. Progress lines go to %TEMP%\Mikroserv-Setup.log; exit 0 = installed.
    /// </summary>
    private static int Quiet(string[] args, string server)
    {
        var log = Path.Combine(Path.GetTempPath(), "Mikroserv-Setup.log");
        void Write(string line) { try { File.AppendAllText(log, DateTime.UtcNow.ToString("u") + " " + line + Environment.NewLine); } catch (IOException) { } }
        var choices = new SetupChoices
        {
            Cloud = !args.Any(a => a.Equals("/local", StringComparison.OrdinalIgnoreCase)), PcName = Arg(args, "/name="), Person = Arg(args, "/person="),
            Company = Arg(args, "/company="), Contact = Arg(args, "/contact="), Note = Arg(args, "/note="),
        };
        var last = "";
        var engine = new SetupEngine(server, p => { var t = $"[{p.Step + 1}/{SetupEngine.Steps.Length}] {SetupEngine.Steps[p.Step]}: {p.Text}"; if (t != last) { Write(t); last = t; } });
        try
        {
            engine.RunAsync(choices, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Write($"installed {engine.InstalledVersion}; device {engine.DeviceId} {engine.DeviceStatus}; registered before: {engine.WasRegistered}; helper started: {engine.HelperStarted}");
            return 0;
        }
        catch (Exception e)
        {
            Write("failed: " + e.Message);
            return 1;
        }
    }

    private static int Uninstall(string[] args, Icon? icon)
    {
        var self = Process.GetCurrentProcess().MainModule!.FileName;
        if (self.StartsWith(SetupEngine.ProgramDir + "\\", StringComparison.OrdinalIgnoreCase))
        {
            // Run from a temp copy: this file is inside the folder the uninstall deletes.
            var temp = Path.Combine(Path.GetTempPath(), "Mikroserv-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
            File.Copy(self, temp, true);
            Process.Start(new ProcessStartInfo(temp, string.Join(" ", args.Select(a => "\"" + a + "\""))) { UseShellExecute = true })?.Dispose();
            return 0;
        }
        if (MessageBox.Show("Remove Mikroserv IT Support from this computer?\r\n\r\nMikroserv can then no longer support it.", "Mikroserv IT Support",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
        using var form = new Form
        {
            Text = "Removing Mikroserv IT Support", FormBorderStyle = FormBorderStyle.FixedDialog, ClientSize = new Size(420, 110), StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false, MinimizeBox = false, ControlBox = false, BackColor = Color.White, Font = new Font("Segoe UI", 9.75f), AutoScaleMode = AutoScaleMode.Dpi,
        };
        if (icon is not null) form.Icon = icon;
        var label = new Label { Text = "Removing…", AutoSize = false, Bounds = new Rectangle(24, 24, 372, 24) };
        var bar = new ProgressBar { Style = ProgressBarStyle.Marquee, Bounds = new Rectangle(24, 60, 372, 16) };
        form.Controls.AddRange(new Control[] { label, bar });
        var failed = (string?)null;
        form.Shown += async (_, _) =>
        {
            try { await Task.Run(() => SetupEngine.Uninstall(s => form.BeginInvoke(new Action(() => label.Text = s)))); }
            catch (Exception e) { failed = e.Message; }
            form.Close();
        };
        Application.Run(form);
        MessageBox.Show(failed is null ? "Mikroserv IT Support was removed from this computer." : "Mikroserv IT Support could not be removed completely: " + failed,
            "Mikroserv IT Support", MessageBoxButtons.OK, failed is null ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        return failed is null ? 0 : 1;
    }
}
