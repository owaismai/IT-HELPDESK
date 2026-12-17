// Unit tests of the tool runner's parts: the ITCC_RESULT parser, the schema-subset validators (params and output, with
// the server's error texts), the bounded output capture and log fitting, and the tool store (sha256, names, cache).
using System.Text;
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tests;

public class ResultParserTests
{
    [Fact]
    public void Last_result_line_wins()
    {
        var r = ResultParser.Parse("ITCC_RESULT {\"ok\":false}\nmore text\r\nITCC_RESULT {\"ok\":true,\"n\":2}\r\ntrailing words\n");
        Assert.True(r.Ok);
        Assert.Equal(2, (int)r.Output!["n"]!);
    }

    [Fact]
    public void Missing_line_bad_json_and_non_objects_are_reported()
    {
        var none = ResultParser.Parse("hello\n  ITCC_RESULT {\"ok\":true}\nITCC_RESULTS {}\n");   // indented or another word: not a result line
        Assert.False(none.Found);
        Assert.Equal("no ITCC_RESULT line in the output", none.Error);
        var bad = ResultParser.Parse("ITCC_RESULT {\"ok\":tr");
        Assert.True(bad.Found);
        Assert.Null(bad.Output);
        Assert.StartsWith("the ITCC_RESULT line is not valid JSON", bad.Error);
        Assert.Equal("the ITCC_RESULT line is not a JSON object", ResultParser.Parse("ITCC_RESULT [1,2]").Error);
        Assert.False(ResultParser.Parse("ITCC_RESULT {\"a\":1,\"a\":2}").Ok);                     // duplicate keys refused
        Assert.False(ResultParser.Parse("").Found);
    }

    [Fact]
    public void Truncated_output_keeps_the_last_line_unless_the_line_itself_was_cut()
    {
        var capture = new CappedText(1000);
        capture.Append(new string('x', 5000) + "\nITCC_RESULT {\"ok\":true}\n");
        Assert.True(capture.Truncated);
        Assert.True(ResultParser.Parse(capture.ToString()).Ok);

        var cut = new CappedText(100);
        cut.Append("ITCC_RESULT {\"ok\":true,\"data\":\"" + new string('y', 500) + "\"}\n");
        var r = ResultParser.Parse(cut.ToString());
        Assert.True(r.Found);                                                // the head still starts the line ...
        Assert.False(r.Ok);                                                  // ... but its JSON was cut: bad_result
    }
}

public class ValidatorTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static readonly JsonObject Params = Obj("""
        {"type":"object","additionalProperties":false,"required":["scopes"],"properties":{
          "scopes":{"type":"array","maxItems":3,"items":{"enum":["windows_temp","user_temps","recycle_bin"]}},
          "older_than_hours":{"type":"integer","minimum":1,"maximum":720,"default":24},
          "note":{"type":"string","maxLength":5},
          "ratio":{"type":"number"},
          "mode":{"enum":["a","b"]}}}
        """);

    [Fact]
    public void Good_params_pass()
    {
        Assert.True(ParamsValidator.Check(Params, Obj("""{"scopes":["windows_temp","recycle_bin"],"older_than_hours":48,"ratio":0.5,"mode":"b"}""")).Ok);
        Assert.True(ParamsValidator.Check(Params, Obj("""{"scopes":[],"older_than_hours":2.0}""")).Ok);     // 2.0 is an integer, as in JavaScript
    }

    [Fact]
    public void Bad_params_give_the_servers_messages()
    {
        var r = ParamsValidator.Check(Params, Obj("""{"scopes":["windows_temp","everything","user_temps","recycle_bin"],"older_than_hours":0.5,"note":"too long","mode":"c","extra":1}"""));
        Assert.False(r.Ok);
        Assert.Equal(
        [
            "scopes: must have at most 3 items",
            "scopes[1]: must be one of windows_temp, user_temps, recycle_bin",
            "older_than_hours: must be an integer",
            "note: must be at most 5 characters",
            "mode: must be one of a, b",
            "extra: is not allowed",
        ], r.Errors);
        Assert.Equal(["scopes: is required"], ParamsValidator.Check(Params, new JsonObject()).Errors);
        Assert.Equal(["older_than_hours: must be at least 1"], ParamsValidator.Check(Params, Obj("""{"scopes":[],"older_than_hours":0}""")).Errors);
        Assert.Equal(["scopes: must not be null"], ParamsValidator.Check(Params, Obj("""{"scopes":null}""")).Errors);
        Assert.Equal(["scopes: must be a list"], ParamsValidator.Check(Params, Obj("""{"scopes":"windows_temp"}""")).Errors);
    }

    [Fact]
    public void No_schema_accepts_only_empty_params()
    {
        Assert.True(ParamsValidator.Check(null, new JsonObject()).Ok);
        Assert.True(ParamsValidator.Check(null, null).Ok);
        Assert.False(ParamsValidator.Check(null, Obj("""{"a":1}""")).Ok);
    }

    [Fact]
    public void Output_schema_allows_extra_fields_when_it_says_so_and_checks_nested_lists()
    {
        var schema = Obj("""
            {"type":"object","additionalProperties":true,"required":["ok","printers"],"properties":{
              "ok":{"type":"boolean"},
              "printers":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["name"],"properties":{
                 "name":{"type":"string"},"jobs":{"type":"array","items":{"type":"integer"}},"port":{"type":"string","nullable":true}}}}}}
            """);
        Assert.True(OutputValidator.Check(schema, Obj("""{"ok":true,"printers":[{"name":"HP","jobs":[1,2],"port":null}],"spooler":"Running"}""")).Ok);
        var bad = OutputValidator.Check(schema, Obj("""{"ok":"yes","printers":[{"jobs":[1,"x"],"colour":true}]}"""));
        Assert.Equal(["ok: must be true or false", "printers[0].name: is required", "printers[0].jobs[1]: must be an integer", "printers[0].colour: is not allowed"], bad.Errors);
        Assert.True(OutputValidator.Check(null, Obj("""{"ok":true,"x":1}""")).Ok);
        Assert.False(OutputValidator.Check(null, Obj("""{"ok":"true"}""")).Ok);
    }

    [Fact]
    public void Pattern_and_any_and_additional_properties_schema_match_the_server()
    {
        var schema = Obj("""{"type":"object","properties":{"host":{"type":"string","pattern":"^[a-z0-9.-]+$"},"x":{"type":"any"}},"additionalProperties":{"type":"integer"}}""");
        Assert.True(SchemaSubset.Validate(schema, Obj("""{"host":"print-srv.local","x":null,"port":445}""")).Ok);
        Assert.Equal(["host: has the wrong format", "port: must be an integer"], SchemaSubset.Validate(schema, Obj("""{"host":"a b","port":"445"}""")).Errors);
    }
}

public class CappedTextTests
{
    [Fact]
    public void Keeps_head_and_tail_and_says_how_much_was_cut()
    {
        var c = new CappedText(10);
        c.Append("0123456789ABCDEFGHIJ");
        Assert.True(c.Truncated);
        Assert.Equal(20, c.TotalChars);
        Assert.Equal("01234\n[itcc-agent: 10 characters cut here]\nFGHIJ", c.ToString());
        var small = new CappedText(10);
        small.Append("abc");
        Assert.Equal("abc", small.ToString());
        Assert.False(small.Truncated);
    }

    [Fact]
    public void Log_fits_the_byte_limit_without_splitting_characters()
    {
        var stdout = string.Concat(Enumerable.Repeat("😀é", 50_000));          // 6 bytes per pair: 300 KB
        var stderr = new string('e', 100_000);
        var (o, e, cut) = LogText.Fit(stdout, stderr);
        Assert.True(cut);
        Assert.True(Encoding.UTF8.GetByteCount(o) + Encoding.UTF8.GetByteCount(e) <= LogText.MaxLogBytes);
        Assert.DoesNotContain('\uFFFD', Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(o)));   // no half emoji
        Assert.StartsWith("😀é", o);
        Assert.EndsWith("😀é", o);
        Assert.Contains("bytes cut here", e);
        Assert.Equal(("a", "b", false), LogText.Fit("a", "b"));
    }
}

public class ToolStoreTests
{
    private sealed class Source
    {
        public byte[] Bytes = Encoding.ASCII.GetBytes("Emit-Result @{ ok = $true }\r\n");
        public string? Header;
        public int Calls;
        public Task<ToolDownload> Download(string name, string version, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ToolDownload(200, Bytes, Header, null));
        }
    }

    [Fact]
    public async Task Stores_only_bytes_with_the_manifest_sha256_and_uses_the_cache()
    {
        using var dir = new TempDir();
        var source = new Source();
        var store = new ToolStore(dir.Combine("tools"), source.Download, NullLogger.Instance);
        var sha = Sha256.Hex(source.Bytes);

        var first = await store.EnsureAsync("diag.services", "1", sha, CancellationToken.None);
        Assert.True(first.Ok);
        Assert.False(first.FromCache);
        Assert.Equal(dir.Combine("tools", "diag.services", "1", "run.ps1"), first.ScriptPath);
        var second = await store.EnsureAsync("diag.services", "1", sha.ToUpperInvariant(), CancellationToken.None);
        Assert.True(second.FromCache);
        Assert.Equal(1, source.Calls);

        // A cached file changed on disk is not trusted: fetched again.
        File.WriteAllText(first.ScriptPath!, "tampered");
        var third = await store.EnsureAsync("diag.services", "1", sha, CancellationToken.None);
        Assert.False(third.FromCache);
        Assert.Equal(source.Bytes, File.ReadAllBytes(third.ScriptPath!));
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task Sha256_mismatch_is_refused_and_nothing_is_written()
    {
        using var dir = new TempDir();
        var source = new Source();
        var store = new ToolStore(dir.Combine("tools"), source.Download, NullLogger.Instance);
        var wrong = await store.EnsureAsync("diag.services", "1", new string('0', 64), CancellationToken.None);
        Assert.False(wrong.Ok);
        Assert.StartsWith("sha256_mismatch: the downloaded script", wrong.Error);
        Assert.False(Directory.Exists(dir.Combine("tools", "diag.services")));

        source.Header = new string('1', 64);                                 // bytes fine, but the server's header disagrees
        var header = await store.EnsureAsync("diag.services", "1", Sha256.Hex(source.Bytes), CancellationToken.None);
        Assert.StartsWith("sha256_mismatch: the server's X-ITCC-Sha256", header.Error);

        var noSha = await store.EnsureAsync("diag.services", "1", null, CancellationToken.None);
        Assert.StartsWith("tool_not_in_manifest", noSha.Error);
        var offline = await new ToolStore(dir.Combine("other"), source.Download, NullLogger.Instance).EnsureAsync("diag.services", "1", Sha256.Hex(source.Bytes), CancellationToken.None, allowDownload: false);
        Assert.StartsWith("not_downloaded", offline.Error);
    }

    [Theory]
    [InlineData("..", "1")]
    [InlineData(".", "1")]
    [InlineData("...", "1")]
    [InlineData("diag/services", "1")]
    [InlineData("diag\\services", "1")]
    [InlineData("diag services", "1")]
    [InlineData("", "1")]
    [InlineData("diag.services", "../1")]
    [InlineData("diag.services", "1:2")]
    public async Task Unsafe_names_are_refused_without_a_download(string name, string version)
    {
        using var dir = new TempDir();
        var source = new Source();
        var store = new ToolStore(dir.Combine("tools"), source.Download, NullLogger.Instance);
        var r = await store.EnsureAsync(name, version, Sha256.Hex(source.Bytes), CancellationToken.None);
        Assert.False(r.Ok);
        Assert.StartsWith("unsafe_tool_name", r.Error);
        Assert.Equal(0, source.Calls);
        Assert.False(ToolStore.IsSafeName(name) && ToolStore.IsSafeName(version));
    }

    [Fact]
    public void Plain_names_are_safe()
    {
        Assert.True(ToolStore.IsSafeName("printer.spooler_reset"));
        Assert.True(ToolStore.IsSafeName("1"));
        Assert.True(ToolStore.IsSafeName("a-b_c.1"));
    }
}
