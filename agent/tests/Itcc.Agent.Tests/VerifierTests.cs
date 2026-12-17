// The verification rules against FakeProbes: every kind passing and failing, all/any, version comparison (4-part, 2-part,
// "25.00" >= "24.00", "24.10" > "24.08"), and every way a rule can be unevaluable, which must never give ok: true.
using System.Text.Json.Nodes;
using Itcc.Agent.Tools.Verification;

namespace Itcc.Agent.Tests;

public class VerifierTests
{
    private const string Uninstall7Zip = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\7-Zip";
    private const string Code = "{23170F69-40C1-2702-2408-000001000000}";

    private static JsonObject Rule(string json) => JsonNode.Parse(json)!.AsObject();

    private static FakeProbes Pc()
    {
        var p = new FakeProbes();
        p.Services["Spooler"] = "Running";
        p.Services["wuauserv"] = "Stopped";
        p.SetRegistry("HKLM", Uninstall7Zip, "DisplayVersion", "25.00");
        p.SetRegistry("HKLM", Uninstall7Zip, "NoModify", 1);
        p.SetRegistry("HKLM", @"SOFTWARE\Policies\Test", "Mode", "Enabled");
        p.SetRegistry("HKLM", @"SOFTWARE\Policies\Test", "Servers", new JsonArray("a", "b"));
        p.Files[@"C:\Program Files\ACME\erp.exe"] = "4.2.0.0";
        p.Files[@"C:\Program Files\ACME\readme.txt"] = null;
        p.MsiCodes.Add(Code);
        p.Printers.Add("FrontDesk-HP");
        p.Winget["7zip.7zip"] = "25.00";
        p.Winget["Old.App"] = "Unknown";
        return p;
    }

    private static VerifyOutcome Eval(string json, FakeProbes? probes = null, VerifyContext? ctx = null) => Verifier.Evaluate(Rule(json), probes ?? Pc(), ctx);

    [Theory]
    [InlineData("""{"kind":"service_state","service":"Spooler","state":"Running"}""", true)]
    [InlineData("""{"kind":"service_state","service":"spooler","state":"running"}""", true)]
    [InlineData("""{"kind":"service_state","service":"wuauserv","state":"Running"}""", false)]
    [InlineData("""{"kind":"service_state","service":"wuauserv","state":"Stopped"}""", true)]
    [InlineData("""{"kind":"service_state","service":"NoSuchSvc","state":"Stopped"}""", false)]
    [InlineData("""{"kind":"registry_exists","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip"}""", true)]
    [InlineData("""{"kind":"registry_exists","hive":"HKEY_LOCAL_MACHINE","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion"}""", true)]
    [InlineData("""{"kind":"registry_exists","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"Nope"}""", false)]
    [InlineData("""{"kind":"registry_exists","hive":"HKLM","path":"SOFTWARE\\Nothing"}""", false)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Policies\\Test","value":"Mode","equals":"enabled"}""", true)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Policies\\Test","value":"Mode","equals":"Disabled"}""", false)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"NoModify","equals":1}""", true)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"NoModify","equals":"1"}""", true)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"NoModify","equals":true}""", true)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"NoModify","equals":0}""", false)]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Policies\\Test","value":"Servers","equals":["a","b"]}""", true)]
    [InlineData("""{"kind":"registry_version","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion","op":">=","version":"24.00"}""", true)]
    [InlineData("""{"kind":"registry_version","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion","op":"==","version":"25"}""", true)]
    [InlineData("""{"kind":"registry_version","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion","op":"<=","version":"24.08"}""", false)]
    [InlineData("""{"kind":"file_exists","path":"%ProgramFiles%\\ACME\\erp.exe"}""", true)]
    [InlineData("""{"kind":"file_exists","path":"%ProgramFiles%\\ACME\\gone.exe"}""", false)]
    [InlineData("""{"kind":"file_version","path":"%ProgramFiles%\\ACME\\erp.exe","op":">=","version":"4.2"}""", true)]
    [InlineData("""{"kind":"file_version","path":"%ProgramFiles%\\ACME\\erp.exe","op":">=","version":"4.10.0.0"}""", false)]
    [InlineData("""{"kind":"file_version","path":"%ProgramFiles%\\ACME\\readme.txt","op":">=","version":"1"}""", false)]
    [InlineData("""{"kind":"msi_product_code","code":"{23170F69-40C1-2702-2408-000001000000}"}""", true)]
    [InlineData("""{"kind":"msi_product_code","code":"{00000000-0000-0000-0000-000000000000}"}""", false)]
    [InlineData("""{"kind":"printer_present","name":"frontdesk-hp"}""", true)]
    [InlineData("""{"kind":"printer_present","name":"Back-Office"}""", false)]
    [InlineData("""{"kind":"winget_installed","id":"7zip.7zip","min_version":"24.00"}""", true)]
    [InlineData("""{"kind":"winget_installed","id":"7zip.7zip"}""", true)]
    [InlineData("""{"kind":"winget_installed","id":"7zip.7zip","min_version":"26"}""", false)]
    [InlineData("""{"kind":"winget_installed","id":"Google.Chrome"}""", false)]
    public void Every_kind(string rule, bool ok) => Assert.Equal(ok, Eval(rule).Ok);

    [Fact]
    public void Details_say_what_was_seen()
    {
        Assert.Equal("service wuauserv is Stopped, expected Running", Eval("""{"kind":"service_state","service":"wuauserv","state":"Running"}""").Detail);
        Assert.Equal(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\7-Zip\DisplayVersion version 25.00 >= 24.00",
            Eval("""{"kind":"registry_version","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion","op":">=","version":"24.00"}""").Detail);
        Assert.Equal(@"C:\Program Files\ACME\erp.exe version 4.2.0.0 is not >= 4.10.0.0",
            Eval("""{"kind":"file_version","path":"%ProgramFiles%\\ACME\\erp.exe","op":">=","version":"4.10.0.0"}""").Detail);
    }

    [Fact]
    public void All_and_any_combine()
    {
        const string good = """{"kind":"service_state","service":"Spooler","state":"Running"}""";
        const string bad = """{"kind":"printer_present","name":"Back-Office"}""";
        Assert.True(Eval($$"""{"all":[{{good}},{"kind":"msi_product_code","code":"{{Code}}"}]}""").Ok);
        var mixed = Eval($$"""{"all":[{{good}},{{bad}}]}""");
        Assert.False(mixed.Ok);
        Assert.StartsWith("all of 2 (1 passed): [ok] service Spooler is Running; [not ok] printer Back-Office is not present", mixed.Detail);
        Assert.True(Eval($$"""{"any":[{{bad}},{{good}}]}""").Ok);
        Assert.False(Eval($$"""{"any":[{{bad}},{{bad}}]}""").Ok);
        Assert.True(Eval($$"""{"any":[{{bad}},{"all":[{{good}},{{good}}]}]}""").Ok);
        Assert.False(Eval("""{"all":[]}""").Ok);                                         // no rules = no evidence
        var deep = good;
        for (var i = 0; i < 12; i++) deep = $$"""{"all":[{{deep}}]}""";
        var tooDeep = Eval(deep);
        Assert.False(tooDeep.Ok);
        Assert.Contains("not evaluable: rule nested deeper than 8", tooDeep.Detail);
    }

    [Theory]
    [InlineData("25.00", ">=", "24.00", true)]
    [InlineData("25.00", "==", "25", true)]
    [InlineData("24.10", ">=", "24.08", true)]
    [InlineData("24.08", ">=", "24.10", false)]
    [InlineData("10.0.26100.1", ">=", "10.0", true)]
    [InlineData("10.0", "==", "10.0.0.0", true)]
    [InlineData("10.0.19045.1", "<=", "10.0.26100.0", true)]
    [InlineData("v1.2.3", "==", "1.2.3", true)]
    [InlineData("4.2.0.0", "<=", "4.1.9999", false)]
    public void Versions_compare_part_by_part(string actual, string op, string wanted, bool holds) =>
        Assert.Equal(holds, VersionCompare.Satisfies(actual, op, wanted));

    [Theory]
    [InlineData("Unknown", ">=", "1")]
    [InlineData("1.2", ">", "1")]
    [InlineData("", ">=", "1")]
    [InlineData("1..2", ">=", "1")]
    public void Incomparable_versions_are_null(string actual, string op, string wanted) => Assert.Null(VersionCompare.Satisfies(actual, op, wanted));

    [Theory]
    [InlineData("""{"kind":"appx_present","name":"x"}""")]
    [InlineData("""{"kind":"none"}""")]
    [InlineData("""{"state":"Running"}""")]
    [InlineData("""{"kind":"service_state","state":"Running"}""")]
    [InlineData("""{"kind":"service_state","service":"Spooler","state":"Paused"}""")]
    [InlineData("""{"kind":"service_state","service":"a;b|c","state":"Running"}""")]
    [InlineData("""{"kind":"registry_exists","hive":"HKXX","path":"SOFTWARE"}""")]
    [InlineData("""{"kind":"registry_value","hive":"HKLM","path":"SOFTWARE\\Policies\\Test","value":"Mode"}""")]
    [InlineData("""{"kind":"registry_version","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip","value":"DisplayVersion","op":">","version":"1"}""")]
    [InlineData("""{"kind":"file_exists","path":"%NOPE%\\x.exe"}""")]
    [InlineData("""{"kind":"file_exists","path":"relative\\x.exe"}""")]
    [InlineData("""{"kind":"msi_product_code","code":"not-a-guid"}""")]
    [InlineData("""{"kind":"winget_installed","id":"bad id'; rm"}""")]
    [InlineData("""{"kind":"winget_installed","id":"Old.App","min_version":"1.0"}""")]
    [InlineData("""{"kind":"output_schema"}""")]
    [InlineData("""{"kind":"service_state","service_param":"service","state":"Running"}""")]
    public void Unevaluable_rules_are_never_ok(string rule)
    {
        var o = Eval(rule);
        Assert.False(o.Ok);
        Assert.StartsWith("not evaluable: ", o.Detail);
    }

    [Theory]
    [InlineData("service", """{"kind":"service_state","service":"Spooler","state":"Running"}""")]
    [InlineData("registry", """{"kind":"registry_exists","hive":"HKLM","path":"SOFTWARE\\Policies\\Test"}""")]
    [InlineData("path", """{"kind":"file_exists","path":"%ProgramFiles%\\ACME\\erp.exe"}""")]
    [InlineData("file", """{"kind":"file_version","path":"%ProgramFiles%\\ACME\\erp.exe","op":">=","version":"1"}""")]
    [InlineData("msi", """{"kind":"msi_product_code","code":"{23170F69-40C1-2702-2408-000001000000}"}""")]
    [InlineData("printer", """{"kind":"printer_present","name":"FrontDesk-HP"}""")]
    [InlineData("winget", """{"kind":"winget_installed","id":"7zip.7zip"}""")]
    public void A_probe_that_cannot_look_gives_not_ok(string probe, string rule)
    {
        var pc = Pc();
        Assert.True(Eval(rule, pc).Ok);
        pc.NotEvaluable.Add(probe);
        var o = Eval(rule, pc);
        Assert.False(o.Ok);
        Assert.StartsWith("not evaluable: fake probe", o.Detail);
    }

    [Fact]
    public void Unavailable_probes_never_pass()
    {
        var o = Verifier.Evaluate(Rule("""{"any":[{"kind":"service_state","service":"Spooler","state":"Running"},{"kind":"file_exists","path":"C:\\x"}]}"""), new UnavailableProbes());
        Assert.False(o.Ok);
    }

    [Fact]
    public void Service_param_and_output_schema_use_the_run_context()
    {
        var ctx = new VerifyContext(new JsonObject { ["service"] = "wuauserv" }, new JsonObject { ["ok"] = true, ["n"] = 1 },
            Rule("""{"type":"object","properties":{"ok":{"type":"boolean"},"n":{"type":"integer"}},"required":["ok","n"]}"""));
        Assert.True(Eval("""{"kind":"service_state","service_param":"service","state":"Stopped"}""", ctx: ctx).Ok);
        Assert.True(Eval("""{"kind":"output_schema"}""", ctx: ctx).Ok);
        Assert.False(Eval("""{"kind":"output_schema"}""", ctx: ctx with { Output = new JsonObject { ["ok"] = false, ["n"] = 1 } }).Ok);
        Assert.False(Eval("""{"kind":"output_schema"}""", ctx: ctx with { Output = new JsonObject { ["ok"] = true, ["n"] = "1" } }).Ok);
        var noSchema = Eval("""{"kind":"output_schema"}""", ctx: ctx with { OutputSchema = null });
        Assert.True(noSchema.Ok);
        Assert.Contains("fields were not checked", noSchema.Detail);
        Assert.False(Eval("""{"kind":"service_state","service_param":"service","state":"Running"}""", ctx: ctx with { Params = new JsonObject { ["service"] = 5 } }).Ok);
    }

    [Fact]
    public void None_checks_nothing()
    {
        Assert.True(Verifier.ChecksNothing(null));
        Assert.True(Verifier.ChecksNothing(Rule("""{"kind":"none","note":"x"}""")));
        Assert.False(Verifier.ChecksNothing(Rule("""{"kind":"output_schema"}""")));
        Assert.False(Verifier.ChecksNothing(Rule("""{"all":[{"kind":"none"}]}""")));
    }

    [Fact]
    public void Detail_is_cut_to_the_servers_2000_characters()
    {
        var o = new VerifyOutcome(false, new string('x', 5000)).ToJson();
        Assert.Equal(2000, ((string)o["detail"]!).Length);
    }
}
