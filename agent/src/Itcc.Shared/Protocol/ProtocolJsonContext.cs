// Source-generated System.Text.Json metadata for every protocol and state type (no reflection, safe to trim).
// Wire bodies: snake_case, nulls left out. State files: the same, indented so a technician can read them.
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Itcc.Shared.Config;
using Itcc.Shared.Journal;

namespace Itcc.Shared.Protocol;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(EnrolRequest))]
[JsonSerializable(typeof(CloudRequest))]
[JsonSerializable(typeof(EnrolResponse))]
[JsonSerializable(typeof(HeartbeatRequest))]
[JsonSerializable(typeof(HeartbeatResponse))]
[JsonSerializable(typeof(HeartbeatStatus))]
[JsonSerializable(typeof(InventoryRequest))]
[JsonSerializable(typeof(JobEnvelope))]
[JsonSerializable(typeof(JobResultRequest))]
[JsonSerializable(typeof(JobProgressRequest))]
[JsonSerializable(typeof(JobLogRequest))]
[JsonSerializable(typeof(TimeResponse))]
[JsonSerializable(typeof(SigningKeyResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(StaffTokenRequest))]
[JsonSerializable(typeof(StaffTokenResponse))]
[JsonSerializable(typeof(SupportRequest))]
[JsonSerializable(typeof(SupportStateResponse))]
[JsonSerializable(typeof(AgentEventsRequest))]
[JsonSerializable(typeof(JsonObject))]
public sealed partial class ProtocolJson : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(AgentSettings))]
[JsonSerializable(typeof(JournalEntry))]
[JsonSerializable(typeof(JsonObject))]
public sealed partial class StateJson : JsonSerializerContext;
