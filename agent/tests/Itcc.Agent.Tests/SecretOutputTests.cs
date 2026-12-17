// Secret-output tools (bitlocker.backup_key, or any tool the signed manifest marks secret_output): the real result reaches the
// server once, from memory; nothing on the PC (journal, job log, any file under the data folder) keeps the recovery password,
// also when the server could not be reached and the journal's copy is sent later.
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;

namespace Itcc.Agent.Tests;

public class SecretOutputTests
{
    private const string Password = "123456-234567-345678-456789-567890-678901-789012-890123";
    private const string Protector = "{11111111-2222-3333-4444-555555555555}";
    private static readonly string Line = $$"""{"ok":true,"volume":"C:","source":"Get-BitLockerVolume","protection":"On","count":1,"protectors":[{"protector_id":"{{Protector}}","recovery_password":"{{Password}}"}],"malformed":0}""";

    private static string EverythingOnDisk(AgentRig rig) => string.Join("\n",
        Directory.EnumerateFiles(rig.Dir.Combine("data"), "*", SearchOption.AllDirectories).Select(f => File.ReadAllText(f)));

    private static async Task<ToolRig> BitLockerRig(string name = "bitlocker.backup_key", bool flag = false)
    {
        var t = await ToolRig.CreateAsync();
        t.AddTool(name, outputSchema: JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"],"additionalProperties":true}""")!.AsObject());
        if (flag) t.Server.ManifestTools.Last()!["secret_output"] = true;
        t.Runner.Handler = (_, _) => Task.FromResult(FakeProcessRunner.Exit(0, $"reading BitLocker {Password}\n" + FakeProcessRunner.Result(Line)));
        return t;
    }

    [Fact]
    public async Task BitLocker_key_goes_to_the_server_once_and_stays_nowhere_on_the_PC()
    {
        using var t = await BitLockerRig();
        var (result, entry) = await t.RunAsync(t.Job(71, "bitlocker.backup_key"));
        Assert.NotNull(result);
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(Password, (string)result["output"]!["protectors"]![0]!["recovery_password"]!);   // the real key, in the one post
        Assert.True(entry.Reported);
        Assert.Single(t.Server.Results);

        var (_, log) = Assert.Single(t.Server.Logs);
        Assert.DoesNotContain(Password, log.ToJsonString());
        Assert.Contains(SecretOutput.ResultLineMask, (string)log["stdout"]!);
        Assert.Equal(SecretOutput.Mask, (string)entry.Result!.Output!["protectors"]![0]!["recovery_password"]!);
        Assert.Equal(Protector, (string)entry.Result.Output["protectors"]![0]!["protector_id"]!);
        Assert.True((bool)entry.Result.Output["redacted_on_pc"]!);
        Assert.DoesNotContain(Password, EverythingOnDisk(t.Rig));
    }

    [Fact]
    public async Task Unreachable_server_never_gets_the_key_written_to_disk()
    {
        using var t = await BitLockerRig();
        t.Server.Override = req => req.Path.EndsWith("/result", StringComparison.Ordinal) ? new FakeResponse(503) : null;
        var (result, entry) = await t.RunAsync(t.Job(72, "bitlocker.backup_key"));
        Assert.Null(result);
        Assert.False(entry.Reported);
        Assert.DoesNotContain(Password, EverythingOnDisk(t.Rig));

        t.Server.Override = null;
        Assert.Equal(1, await t.Rig.Parts.Poller.FlushAsync(CancellationToken.None));   // later: only the redacted copy exists to send
        var (_, sent) = Assert.Single(t.Server.Results);
        Assert.DoesNotContain(Password, sent.ToJsonString());
        Assert.Equal(SecretOutput.Mask, (string)sent["output"]!["protectors"]![0]!["recovery_password"]!);
    }

    [Fact]
    public async Task A_tool_the_manifest_marks_secret_output_is_redacted_too()
    {
        using var t = await BitLockerRig("x.secret_thing", flag: true);
        var (result, entry) = await t.RunAsync(t.Job(73, "x.secret_thing"));
        Assert.Equal(Password, (string)result!["output"]!["protectors"]![0]!["recovery_password"]!);
        Assert.DoesNotContain(Password, EverythingOnDisk(t.Rig));
        Assert.DoesNotContain(Password, t.Server.Logs.Single().Body.ToJsonString());
        Assert.True((bool)entry.Result!.Output!["redacted_on_pc"]!);
    }

    [Fact]
    public async Task An_ordinary_tool_keeps_its_output_in_the_journal()
    {
        using var t = await BitLockerRig("diag.ordinary");
        var (_, entry) = await t.RunAsync(t.Job(74, "diag.ordinary"));
        Assert.Equal(Password, (string)entry.Result!.Output!["protectors"]![0]!["recovery_password"]!);
        Assert.Null(entry.Result.Output["redacted_on_pc"]);
    }

    [Fact]
    public void MaskText_masks_recovery_passwords_and_the_result_line()
    {
        Assert.Equal($"a {SecretOutput.Mask} b", SecretOutput.MaskText($"a {Password} b"));
        Assert.Equal("123456-234567", SecretOutput.MaskText("123456-234567"));
        Assert.Equal($"x\n{SecretOutput.ResultLineMask}\n", SecretOutput.MaskText("x\nITCC_RESULT {\"ok\":true}\n", resultLine: true));
    }
}
