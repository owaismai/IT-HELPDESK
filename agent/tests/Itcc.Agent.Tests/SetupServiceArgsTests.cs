// The Mikroserv setup's sc.exe arguments (11 Dec 2026): a fresh install failed with "StartService FAILED 2" because the service's
// binPath was registered as 'C:\Program Files\ITCC\itcc-host.exe' (Quote turned the inner double quotes into '). sc.exe reads its
// arguments with the C runtime's rules; this test parses the argument the same way and checks the stored command line.
using System.Text;
using Itcc.Setup;
using Xunit;

namespace Itcc.Agent.Tests;

public class SetupServiceArgsTests
{
    // The MSVC CRT / CommandLineToArgvW rules: 2n backslashes + " -> n backslashes and a quote toggle; 2n+1 backslashes + " -> n
    // backslashes and a literal quote; other backslashes are literal.
    private static List<string> Argv(string cmd)
    {
        var args = new List<string>(); var cur = new StringBuilder(); bool inQ = false, any = false;
        for (var i = 0; i < cmd.Length; i++)
        {
            var c = cmd[i];
            if (c == '\\')
            {
                var n = 0; while (i < cmd.Length && cmd[i] == '\\') { n++; i++; }
                if (i < cmd.Length && cmd[i] == '"') { cur.Append('\\', n / 2); if (n % 2 == 1) cur.Append('"'); else { inQ = !inQ; } any = true; }
                else { cur.Append('\\', n); i--; any = true; }
            }
            else if (c == '"') { inQ = !inQ; any = true; }
            else if (c == ' ' && !inQ) { if (any) { args.Add(cur.ToString()); cur.Clear(); any = false; } }
            else { cur.Append(c); any = true; }
        }
        if (any) args.Add(cur.ToString());
        return args;
    }

    [Fact]
    public void BinPath_keeps_the_path_in_double_quotes()
    {
        var exe = @"C:\Program Files\ITCC\itcc-host.exe";
        var a = Argv($"create \"ITCC Host\" binPath= {SetupArgs.ScBinPath(exe)} start= auto");
        Assert.Equal(new[] { "create", "ITCC Host", "binPath=", "\"" + exe + "\"", "start=", "auto" }, a);
    }

    [Fact]
    public void Quote_alone_would_have_broken_it()
    {
        var exe = @"C:\Program Files\ITCC\itcc-host.exe";
        Assert.Equal("'" + exe + "'", Argv("binPath= " + SetupArgs.Quote("\"" + exe + "\""))[1]);
    }
}
