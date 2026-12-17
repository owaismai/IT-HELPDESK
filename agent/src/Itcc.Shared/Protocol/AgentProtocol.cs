// The bodies the agent sends to and receives from the server's agent API (/agent/v1, planning/05_API.md 8.1 and
// itcc/server/modules/devices + jobs). Names are written snake_case on the wire; a null field is left out.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Itcc.Shared.Protocol;

/// <summary>The ten inventory sections, in the order the server asks for them.</summary>
public static class InventorySections
{
    public static readonly IReadOnlyList<string> All = ["os", "hardware", "disks", "network", "apps", "services", "updates", "security", "printers", "users"];
}

public static class DeviceStatuses
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Blocked = "blocked";
    public const string Retired = "retired";
}

// ---- POST /agent/v1/enrol (unsigned) ---------------------------------------------------------------------------------
public sealed class EnrolRequest
{
    /// <summary>The one-time code; null when the PC asks instead (Request: the Mikroserv IT Support setup, 10 Dec 2026).</summary>
    public string? Code { get; init; }
    public EnrolAsk? Request { get; init; }
    public required string Hostname { get; init; }
    public required string BiosSerial { get; init; }
    public required List<string> Macs { get; init; }
    public required OsIdentity Os { get; init; }
    public required string AgentVersion { get; init; }
    public required string PubkeyPem { get; init; }
    /// <summary>dpapi | tpm | software (the server's enum).</summary>
    public required string KeyType { get; init; }
}

/// <summary>Enrolment without a code: the PC becomes pending with who asked. Cloud = "Add this computer to Mikroserv cloud".</summary>
public sealed class EnrolAsk
{
    public string? Name { get; init; }
    public string? Person { get; init; }
    public string? Company { get; init; }
    public string? Contact { get; init; }
    public string? Note { get; init; }
    public bool Cloud { get; init; }
}

/// <summary>POST /agent/v1/cloud-request (signed): a local-only PC asks to join Mikroserv cloud.</summary>
public sealed class CloudRequest
{
    public string? Person { get; init; }
    public string? Contact { get; init; }
    public string? Note { get; init; }
}

public sealed class OsIdentity
{
    public required string Edition { get; init; }
    public required string Build { get; init; }
}

public sealed class EnrolResponse
{
    public long DeviceId { get; init; }
    public string? DeviceStatus { get; init; }
    public int? PollAfterS { get; init; }
}

// ---- POST /agent/v1/heartbeat (signed) -------------------------------------------------------------------------------
public sealed class HeartbeatRequest
{
    public required HeartbeatStatus Status { get; init; }
    public Dictionary<string, string> InventoryHashes { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>A field left null was not measured; it is left out of the JSON rather than guessed.</summary>
public sealed class HeartbeatStatus
{
    public long? UptimeS { get; init; }
    public List<LoggedOnUser>? LoggedOn { get; init; }
    public BatteryState? Battery { get; init; }
    public bool? RebootPending { get; init; }
    public bool? WingetReady { get; init; }
    public string? AgentVersion { get; init; }
}

public sealed class LoggedOnUser
{
    public string? Sid { get; init; }
    public string? Username { get; init; }
    public int? Session { get; init; }
    public string? State { get; init; }
}

public sealed class BatteryState
{
    public int? Percent { get; init; }
    public bool? Charging { get; init; }
}

public sealed class HeartbeatResponse
{
    public string DeviceStatus { get; init; } = "";
    public List<string> WantSections { get; init; } = [];
    public AgentConfig? Config { get; init; }
    public long? ManifestVersion { get; init; }
    /// <summary>The ITCC Support switch (10 Dec 2026, server modules/support); missing on an older server.</summary>
    public SupportStateResponse? Support { get; init; }
}

public sealed class AgentConfig
{
    public int? PollWaitS { get; init; }
    public int? HeartbeatS { get; init; }
}

// ---- POST /agent/v1/inventory (signed) -------------------------------------------------------------------------------
public sealed class InventoryRequest
{
    public required string Section { get; init; }
    /// <summary>sha256 hex of the canonical JSON of <see cref="Data"/>.</summary>
    public required string Hash { get; init; }
    public required JsonObject Data { get; init; }
}

// ---- GET /agent/v1/jobs/next (signed) and POST /agent/v1/jobs/{id}/result ------------------------------------------------
public sealed class JobEnvelope
{
    public JobOffer? Job { get; init; }
}

public sealed class JobOffer
{
    /// <summary>Job id; the server sends a number today (ULID string in the plan), so both are read as text.</summary>
    [JsonConverter(typeof(FlexibleIdConverter))]
    public string Id { get; init; } = "";
    public JsonNode? BatchId { get; init; }
    /// <summary>The tool to run (task 0.4 server). The flat tool_name / tool_version / run_as / timeout_s below repeat it for agent v0.</summary>
    public JobTool? Tool { get; init; }
    public bool? IsTest { get; init; }
    public string? ToolName { get; init; }
    public string? ToolId { get; init; }
    public JsonNode? ToolVersion { get; init; }
    public JsonObject? Params { get; init; }
    public string? RunAs { get; init; }
    public string? NotAfter { get; init; }
    public int? TimeoutS { get; init; }
    public int? Attempt { get; init; }
    /// <summary>R2 tools: {required, title, text, timeout_s}. Asked of the target user at execution time, never cached.</summary>
    public JsonObject? Consent { get; init; }
    /// <summary>Whose session a consent or user step goes to (the reporter, planning/08 11.6); none = the active console user.</summary>
    public string? TargetSid { get; init; }
    /// <summary>
    /// The rule to check after the run (task 0.5): with <see cref="VerifySource"/> "job" it is the job's own rule (a catalogue
    /// item's detection rule, not in the signed manifest) and the agent checks it instead of the tool's; with "tool" (or none)
    /// the agent uses the signed manifest's rule for the tool and ignores this copy.
    /// </summary>
    public JsonNode? Verify { get; init; }
    /// <summary>job | tool: where <see cref="Verify"/> comes from.</summary>
    public string? VerifySource { get; init; }
    /// <summary>The catalogue item an app.* job installs (a number today), for logs and the verify detail.</summary>
    public JsonNode? CatalogueItemId { get; init; }
}

/// <summary>The tool part of a job offer. Not signed: the agent trusts only what the signed manifest says about the same name/version.</summary>
public sealed class JobTool
{
    public string? Name { get; init; }
    /// <summary>A whole number as text ("1"); a number is read as text too.</summary>
    [JsonConverter(typeof(FlexibleIdConverter))]
    public string? Version { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>powershell | native</summary>
    public string? Kind { get; init; }
    public string? Entry { get; init; }
    /// <summary>system | user | both</summary>
    public string? RunAs { get; init; }
    public int? TimeoutS { get; init; }
}

// POST /agent/v1/jobs/{id}/progress
public sealed class JobProgressRequest
{
    public int Attempt { get; init; }
    public int? Percent { get; init; }
    public string? Message { get; init; }
}

// POST /agent/v1/jobs/{id}/log: stdout + stderr of one attempt, together at most 256 KB (UTF-8 bytes).
public sealed class JobLogRequest
{
    public int Attempt { get; init; }
    public string? Stdout { get; init; }
    public string? Stderr { get; init; }
    public int? ExitCode { get; init; }
    public long? DurationMs { get; init; }
}

public sealed class JobResultRequest
{
    public int Attempt { get; init; }
    /// <summary>succeeded | failed | interrupted | expired | declined_by_user</summary>
    public required string Status { get; init; }
    public int? ExitCode { get; init; }
    public JsonObject? Output { get; init; }
    public JsonObject? Verify { get; init; }
    public string? Error { get; init; }
    public string? StartedAt { get; init; }
    public string? FinishedAt { get; init; }
    /// <summary>Consent evidence {sid, answer: allow|deny|timeout|no_user, at}: on declined_by_user and on every result of a job that asked.</summary>
    public JsonObject? Consent { get; init; }
}

// ---- POST /agent/v1/staff-token (signed): a one-time link to a self-service page for the signed-in user ----------------------
public sealed class StaffTokenRequest
{
    public required string Sid { get; init; }
    public required string Username { get; init; }
    public string? DisplayName { get; init; }
    public int SessionId { get; init; }
    /// <summary>help | install | device: the page the link opens.</summary>
    public required string Page { get; init; }
}

public sealed class StaffTokenResponse
{
    public string? Url { get; init; }
    public string? ExpiresAt { get; init; }
}

// ---- POST /agent/v1/support (signed, 10 Dec 2026): the ITCC Support window's switch, for the user Windows reported ---------------------
public sealed class SupportRequest
{
    /// <summary>on | off | status.</summary>
    public required string Action { get; init; }
    public required string Sid { get; init; }
    public required string Username { get; init; }
    public string? DisplayName { get; init; }
    public int SessionId { get; init; }
    public int? Minutes { get; init; }
    public string? Note { get; init; }
}

public sealed class SupportStateResponse
{
    public bool On { get; init; }
    public string? Since { get; init; }
    public string? Until { get; init; }
    public string? By { get; init; }
    public string? Note { get; init; }
    /// <summary>The server holds technicians back while support is off (setting support_switch).</summary>
    public bool Required { get; init; }
}

// ---- POST /agent/v1/events (signed): helper_attached, helper_detached, consent_shown, consent_answered ----------------------
public sealed class AgentEventsRequest
{
    public required List<AgentEvent> Events { get; init; }
}

public sealed class AgentEvent
{
    public required string Kind { get; init; }
    public required string At { get; init; }
    public required JsonObject Data { get; init; }
}

// ---- public helpers ----------------------------------------------------------------------------------------------------
public sealed class TimeResponse
{
    public long Now { get; init; }
    public string? Iso { get; init; }
}

public sealed class SigningKeyResponse
{
    public string KeyId { get; init; } = "";
    public string PublicKeyPem { get; init; } = "";
    public string Alg { get; init; } = "";
}

public sealed class ErrorResponse
{
    public ErrorBody? Error { get; init; }
}

public sealed class ErrorBody
{
    public string? Code { get; init; }
    public string? Message { get; init; }
    public long? Now { get; init; }
    public List<string>? Errors { get; init; }
}

/// <summary>Reads an id given as a JSON number or string; writes it back as a string.</summary>
public sealed class FlexibleIdConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString() ?? "",
        JsonTokenType.Number => reader.TryGetInt64(out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : reader.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new JsonException("job id must be a number or a string"),
    };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
