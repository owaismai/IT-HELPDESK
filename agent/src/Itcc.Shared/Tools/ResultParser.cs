// Reads a tool's result from its stdout: the LAST line that starts with "ITCC_RESULT " carries compact JSON (the tool's
// output object, itcc/tools/_lib/header.ps1 Emit-Result). No such line, JSON that does not parse, or JSON that is not an
// object are reported as such; the tool runner turns them into a failed result "bad_result".
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Itcc.Shared.Tools;

/// <summary>Found = a result line was there; Output = its JSON object (null when it did not parse); Error = what was wrong.</summary>
public sealed record ParsedResult(bool Found, JsonObject? Output, string? Error)
{
    public bool Ok => Output is not null;
}

public static class ResultParser
{
    public const string Prefix = "ITCC_RESULT ";

    public static ParsedResult Parse(string stdout)
    {
        string? line = null;
        var end = stdout.Length;
        while (end > 0)
        {
            var start = stdout.LastIndexOf('\n', end - 1);
            var candidate = stdout.AsSpan(start + 1, end - start - 1).TrimEnd('\r');
            if (candidate.StartsWith(Prefix, StringComparison.Ordinal))
            {
                line = candidate[Prefix.Length..].ToString();
                break;
            }
            if (start < 0) break;
            end = start;
        }
        if (line is null) return new ParsedResult(false, null, "no ITCC_RESULT line in the output");
        try
        {
            var node = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
            if (node is not JsonObject o) return new ParsedResult(true, null, "the ITCC_RESULT line is not a JSON object");
            _ = o.Count;                                    // materialise now: a duplicate key throws here, not later
            return new ParsedResult(true, o, null);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return new ParsedResult(true, null, $"the ITCC_RESULT line is not valid JSON: {e.Message}");
        }
    }
}
