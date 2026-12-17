// Tools whose output is a secret (itcc/tools/README.md "The key escrow"): bitlocker.backup_key prints the system drive's BitLocker
// recovery password in its result line. The agent posts that result to the server ONCE, from memory, and keeps nothing of it on the
// PC: the journal holds a redacted copy (so a crash or an unreachable server can only ever re-send the redacted one, which the
// server's escrow refuses: the job then ends failed, never with a lost or leaked key), the job log it posts has the result line
// and anything shaped like a recovery password masked, and the agent's own log never carries the output. A tool is secret when
// the signed manifest marks it `secret_output: true`, or by name (Names) for a server that does not send the flag yet.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Tools;

public static partial class SecretOutput
{
    /// <summary>Tools whose output is secret even without the manifest flag.</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal) { "bitlocker.backup_key" };

    public const string Mask = "[redacted]";
    public const string ResultLineMask = "ITCC_RESULT [redacted: secret output, sent to the server in the job result only]";

    /// <summary>A BitLocker recovery password: 8 groups of 6 digits.</summary>
    [GeneratedRegex(@"\b\d{6}(?:-\d{6}){7}\b")]
    private static partial Regex RecoveryPassword();

    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase) { "recovery_password", "password", "recoverypassword" };

    public static bool IsSecret(ManifestTool tool) => tool.SecretOutput || Names.Contains(tool.Name);

    /// <summary>The text with every recovery password masked (and, for stdout, the ITCC_RESULT line replaced).</summary>
    public static string? MaskText(string? text, bool resultLine = false)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = RecoveryPassword().Replace(text, Mask);
        if (!resultLine) return masked;
        var lines = masked.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].TrimStart().StartsWith("ITCC_RESULT ", StringComparison.Ordinal)) lines[i] = lines[i].EndsWith('\r') ? ResultLineMask + "\r" : ResultLineMask;
        return string.Join('\n', lines);
    }

    /// <summary>A copy with secret-named fields and recovery-password-shaped strings masked, marked redacted_on_pc.</summary>
    public static JsonObject? RedactObject(JsonObject? o, bool mark = true)
    {
        if (o is null) return null;
        var copy = (JsonObject)Redact(o)!;
        if (mark) copy["redacted_on_pc"] = true;
        return copy;
    }

    private static JsonNode? Redact(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => new JsonObject(obj.Select(kv => KeyValuePair.Create(kv.Key,
            SecretKeys.Contains(kv.Key) && kv.Value is not null ? (JsonNode?)JsonValue.Create(Mask) : Redact(kv.Value)))),
        JsonArray arr => new JsonArray(arr.Select(Redact).ToArray()),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(MaskText(v.GetValue<string>())),
        _ => node.DeepClone(),
    };

    /// <summary>The result as the journal may keep it: output, verify and error masked; everything else as it is.</summary>
    public static JobResultRequest Redact(JobResultRequest r) => new()
    {
        Attempt = r.Attempt,
        Status = r.Status,
        ExitCode = r.ExitCode,
        Output = RedactObject(r.Output),
        Verify = RedactObject(r.Verify, mark: false),
        Error = MaskText(r.Error),
        StartedAt = r.StartedAt,
        FinishedAt = r.FinishedAt,
        Consent = r.Consent?.DeepClone() as JsonObject,
    };
}
