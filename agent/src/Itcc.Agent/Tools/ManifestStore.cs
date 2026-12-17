// Reads the manifest ManifestSync stored (state/manifest.json) and checks its signature again with the pinned server key
// every time it is read, so a file changed on disk is never trusted. Gives the tool runner the signed facts about one
// tool version: sha256, kind, run_as, timeout, params_schema, output_schema (when the server sends it), verify and the runtime
// (backlog 2.10: which PowerShell starts the script, winps or pwsh7; a manifest without it means Windows PowerShell 5.1).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools;

/// <summary>One tool entry of the signed manifest.</summary>
public sealed record ManifestTool(
    string Name,
    string Version,
    string? Sha256,
    string Kind,
    string RunAs,
    string Entry,
    int? TimeoutS,
    bool Idempotent,
    JsonObject? ParamsSchema,
    JsonObject? OutputSchema,
    JsonNode? Verify,
    bool TestOnly,
    bool NeedsUser = false,
    bool SecretOutput = false,
    string Runtime = ToolRuntimes.WindowsPowerShell)
{
    public static ManifestTool? From(JsonObject o)
    {
        var name = Text(o["name"]);
        var version = Text(o["version"]);
        if (name is null || version is null) return null;
        return new ManifestTool(name, version, Text(o["sha256"])?.ToLowerInvariant(), Text(o["kind"]) ?? "powershell", Text(o["run_as"]) ?? "system",
            Text(o["entry"]) ?? "run.ps1", Int(o["timeout_s"]), o["idempotent"] is JsonValue i && i.TryGetValue<bool>(out var b) && b,
            o["params_schema"] as JsonObject, o["output_schema"] as JsonObject, o["verify"]?.DeepClone(),
            o["test_only"] is JsonValue t && t.TryGetValue<bool>(out var tb) && tb,
            NeedsUserOf(o),
            o["secret_output"] is JsonValue so && so.TryGetValue<bool>(out var sb) && sb,
            Text(o["runtime"]) ?? ToolRuntimes.WindowsPowerShell);
    }

    /// <summary>
    /// needs_user as the server resolves it (itcc/server modules/tools): the manifest's value when it carries one, else true
    /// for an R2 tool and false otherwise, so an older manifest without the field never runs an R2 tool with nobody there.
    /// </summary>
    public static bool NeedsUserOf(JsonObject o) =>
        o["needs_user"] is JsonValue nu && nu.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            ? nu.GetValueKind() == JsonValueKind.True
            : Text(o["tier"]) == "R2";

    /// <summary>A string, or a number written as invariant text; null otherwise.</summary>
    public static string? Text(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.TryGetValue<long>(out var n) ? n.ToString(CultureInfo.InvariantCulture) : v.GetValue<double>().ToString("R", CultureInfo.InvariantCulture),
            _ => null,
        }
        : null;

    private static int? Int(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;
}

/// <summary>One entry of the signed manifest's packages list (task 0.5): an own package a job may download.</summary>
public sealed record ManifestPackage(string Id, string? Sha256, long? Size, string? Filename, string? InstallerType, bool TestOnly)
{
    public static ManifestPackage? From(JsonObject o) => ManifestTool.Text(o["id"]) is { } id
        ? new ManifestPackage(id, ManifestTool.Text(o["sha256"])?.ToLowerInvariant(), Long(o["size"]), ManifestTool.Text(o["filename"]),
            ManifestTool.Text(o["installer_type"]), o["test_only"] is JsonValue t && t.GetValueKind() == JsonValueKind.True)
        : null;

    internal static long? Long(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) ? n : null;
}

/// <summary>One file of the agent build the signed manifest offers (task 0.6).</summary>
public sealed record ManifestAgentFile(string Name, string Sha256, long Size);

/// <summary>The signed manifest's agent entry {version, channel, files:[{name, sha256, size}]}: the build this PC may update to.</summary>
public sealed record ManifestAgentBuild(string Version, string? Channel, IReadOnlyList<ManifestAgentFile> Files)
{
    /// <summary>The entry, or null and why it is unusable (a file without name, sha256 or size makes the whole entry unusable).</summary>
    public static (ManifestAgentBuild? Build, string? Error) From(JsonNode? node)
    {
        if (node is null) return (null, "the signed manifest offers no agent build");
        if (node is not JsonObject o || ManifestTool.Text(o["version"]) is not { } version) return (null, "the manifest's agent entry has no version");
        if (o["files"] is not JsonArray list || list.Count == 0) return (null, $"the manifest's agent entry {version} lists no files");
        var files = new List<ManifestAgentFile>();
        foreach (var f in list)
        {
            if (f is not JsonObject fo || ManifestTool.Text(fo["name"]) is not { } name || ManifestTool.Text(fo["sha256"])?.ToLowerInvariant() is not { Length: 64 } sha
                || ManifestPackage.Long(fo["size"]) is not { } size || size < 0)
                return (null, $"the manifest's agent entry {version} has a file without name, sha256 or size");
            files.Add(new ManifestAgentFile(name, sha, size));
        }
        return (new ManifestAgentBuild(version, ManifestTool.Text(o["channel"]), files), null);
    }

    public JsonObject ToJson() => new()
    {
        ["version"] = Version,
        ["channel"] = Channel,
        ["files"] = new JsonArray(Files.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["sha256"] = f.Sha256, ["size"] = f.Size }).ToArray()),
    };
}

public sealed class ManifestStore(string manifestFile, SettingsStore settings)
{
    /// <summary>The stored manifest when its signature checks out with the pinned key; otherwise null and why.</summary>
    public (JsonObject? Manifest, string? Error) LoadVerified()
    {
        var s = settings.Snapshot();
        if (string.IsNullOrEmpty(s.SigningKeyPem) || string.IsNullOrEmpty(s.SigningKeyId)) return (null, "no pinned server signing key");
        if (!File.Exists(manifestFile)) return (null, "no manifest stored yet");
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(File.ReadAllText(manifestFile))?.AsObject() ?? throw new JsonException("empty");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException)
        {
            return (null, $"the stored manifest cannot be read: {e.Message}");
        }
        using var verifier = new ManifestVerifier(s.SigningKeyPem, s.SigningKeyId);
        var check = verifier.Verify(manifest);
        return check.Ok ? (manifest, null) : (null, $"the stored manifest fails its signature check: {check.Error}");
    }

    /// <summary>The entry for exactly this name and version, or null and why.</summary>
    public (ManifestTool? Tool, string? Error) Find(string name, string version)
    {
        var (manifest, error) = LoadVerified();
        if (manifest is null) return (null, error);
        if (manifest["tools"] is not JsonArray tools) return (null, "the manifest has no tool list");
        foreach (var node in tools)
        {
            if (node is not JsonObject o) continue;
            var t = ManifestTool.From(o);
            if (t is not null && t.Name == name && t.Version == version) return (t, null);
        }
        return (null, $"{name} {version} is not in the signed manifest (version {ManifestTool.Text(manifest["version"]) ?? "?"})");
    }

    /// <summary>The signed manifest's packages entry for catalogue item <paramref name="itemId"/>, or null and why.</summary>
    public (ManifestPackage? Package, string? Error) FindPackage(string itemId)
    {
        var (manifest, error) = LoadVerified();
        if (manifest is null) return (null, error);
        if (manifest["packages"] is JsonArray packages)
        {
            foreach (var node in packages)
            {
                if (node is JsonObject o && ManifestPackage.From(o) is { } p && p.Id == itemId) return (p, null);
            }
        }
        return (null, $"catalogue item {itemId} is not in the signed manifest's packages (version {ManifestTool.Text(manifest["version"]) ?? "?"})");
    }

    /// <summary>The signed manifest's agent entry (the build offered to this PC), or null and why.</summary>
    public (ManifestAgentBuild? Build, string? Error, long? ManifestVersion) AgentBuild()
    {
        var (manifest, error) = LoadVerified();
        if (manifest is null) return (null, error, null);
        var version = manifest["version"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : (long?)null;
        var (build, why) = ManifestAgentBuild.From(manifest["agent"]);
        return (build, why, version);
    }
}
