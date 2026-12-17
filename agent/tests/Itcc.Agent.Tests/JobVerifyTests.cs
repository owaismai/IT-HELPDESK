// Job-level verify rules (task 0.5b): an offer with verify_source "job" is checked with its own rule (a catalogue item's
// detection rule) instead of the tool's, and says so in the verify detail; with verify_source "tool" the signed manifest's
// rule is used whatever the offer's copy says. Plus the new rule kind printer_driver_present.
using System.Text.Json.Nodes;
using Itcc.Agent.Tools.Verification;

namespace Itcc.Agent.Tests;

public class JobVerifyTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject WithVerify(JsonObject job, JsonNode? rule, string source, long? itemId = null)
    {
        job["verify"] = rule?.DeepClone();
        job["verify_source"] = source;
        job["catalogue_item_id"] = itemId;
        return job;
    }

    [Fact]
    public async Task Job_rule_is_used_instead_of_the_tools_and_marked_in_the_detail()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("printer.stage_driver", verify: Obj("""{"kind":"service_state","service":"Spooler","state":"Running"}"""));
        t.Probes.Services["Spooler"] = "Stopped";                              // the tool's own rule would fail
        t.Probes.PrinterDrivers.Add("HP Universal Printing PCL 6");
        var rule = Obj("""{"kind":"printer_driver_present","name":"HP Universal Printing PCL 6"}""");

        var (ok, _) = await t.RunAsync(WithVerify(t.Job(51, "printer.stage_driver"), rule, "job", itemId: 12));
        Assert.True((bool)ok!["verify"]!["ok"]!);
        Assert.Equal("job rule (catalogue item 12): printer driver HP Universal Printing PCL 6 is installed", (string)ok["verify"]!["detail"]!);

        t.Probes.PrinterDrivers.Clear();
        var (missing, _) = await t.RunAsync(WithVerify(t.Job(52, "printer.stage_driver"), rule, "job"));
        Assert.Equal("succeeded", (string)missing!["status"]!);              // it ran; the server turns ok:false into verify_failed
        Assert.False((bool)missing["verify"]!["ok"]!);
        Assert.Equal("job rule: printer driver HP Universal Printing PCL 6 is not installed", (string)missing["verify"]!["detail"]!);
    }

    [Fact]
    public async Task With_verify_source_tool_the_signed_manifests_rule_wins_over_the_offers_copy()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("printer.spooler_reset", verify: Obj("""{"kind":"service_state","service":"Spooler","state":"Running"}"""));
        t.Probes.Services["Spooler"] = "Running";
        var forged = Obj("""{"kind":"file_exists","path":"C:\\nothing\\here.txt"}""");
        var (result, _) = await t.RunAsync(WithVerify(t.Job(53, "printer.spooler_reset"), forged, "tool"));
        Assert.True((bool)result!["verify"]!["ok"]!);
        Assert.Equal("service Spooler is Running", (string)result["verify"]!["detail"]!);   // no mark: the manifest's rule

        // verify_source job without a rule: the manifest's rule too.
        var (none, _) = await t.RunAsync(WithVerify(t.Job(54, "printer.spooler_reset"), null, "job"));
        Assert.Equal("service Spooler is Running", (string)none!["verify"]!["detail"]!);
    }

    [Fact]
    public async Task A_job_rule_of_kind_none_sends_no_verify_and_an_unknown_kind_is_not_ok()
    {
        using var t = await ToolRig.CreateAsync();
        t.AddTool("app.install", verify: Obj("""{"kind":"output_schema"}"""));
        var (none, _) = await t.RunAsync(WithVerify(t.Job(55, "app.install"), Obj("""{"kind":"none"}"""), "job"));
        Assert.Equal("succeeded", (string)none!["status"]!);
        Assert.False(none.ContainsKey("verify"));

        var (odd, _) = await t.RunAsync(WithVerify(t.Job(56, "app.install"), Obj("""{"kind":"appx_present","name":"x"}"""), "job"));
        Assert.False((bool)odd!["verify"]!["ok"]!);
        Assert.Equal("job rule: not evaluable: unknown rule kind 'appx_present'", (string)odd["verify"]!["detail"]!);
    }

    [Fact]
    public void Printer_driver_present_is_evaluated_and_never_ok_without_evidence()
    {
        var probes = new FakeProbes();
        probes.PrinterDrivers.Add("Microsoft IPP Class Driver");
        Assert.True(Verifier.Evaluate(Obj("""{"kind":"printer_driver_present","name":"microsoft ipp class driver"}"""), probes).Ok);
        var absent = Verifier.Evaluate(Obj("""{"kind":"printer_driver_present","name":"Canon Generic Plus"}"""), probes);
        Assert.False(absent.Ok);
        Assert.Equal("printer driver Canon Generic Plus is not installed", absent.Detail);
        Assert.Equal("not evaluable: printer_driver_present needs name", Verifier.Evaluate(Obj("""{"kind":"printer_driver_present"}"""), probes).Detail);
        probes.NotEvaluable.Add("printer_driver");
        var blocked = Verifier.Evaluate(Obj("""{"kind":"printer_driver_present","name":"Microsoft IPP Class Driver"}"""), probes);
        Assert.False(blocked.Ok);
        Assert.StartsWith("not evaluable: ", blocked.Detail);
        Assert.False(Verifier.Evaluate(Obj("""{"kind":"printer_driver_present","name":"x"}"""), new UnavailableProbes()).Ok);
    }

    [Theory]
    [InlineData("HP Universal Printing PCL 6,3,Windows x64", "HP Universal Printing PCL 6")]
    [InlineData("Brother MFC-L2710DW series,4,Windows x64", "Brother MFC-L2710DW series")]
    [InlineData("Odd, Name Driver,3,Windows NT x86", "Odd, Name Driver")]
    [InlineData("NoCommas", "NoCommas")]
    public void Win32_PrinterDriver_names_give_the_driver_name(string wmi, string expected) => Assert.Equal(expected, PrinterDriverNames.NameOf(wmi));
}
