// The fixed set of messages on the agent-helper pipe (planning/03 5.2, README "Helper"): what each side may send, which
// fields each message may carry, and the limits on every value. Whatever the helper sends is data from a user process:
// the agent parses it with fromHelper = true, which accepts only the helper's seven message types, only their own fields
// (an unknown or misplaced field is refused) and only values within the limits. The helper checks the agent's messages
// the same way. A message that fails is a HelperProtocolException and the pipe is closed.
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Itcc.Shared.Helper;

public static class HelperTypes
{
    // agent -> helper
    public const string Hello = "hello";
    public const string Consent = "consent";
    public const string Notify = "notify";
    public const string RunUserStep = "run_user_step";
    public const string StaffToken = "staff_token";
    /// <summary>ITCC Support's state (10 Dec 2026): the answer to a support_request (with its id), or pushed (no id) when it changed.</summary>
    public const string SupportState = "support_state";
    // helper -> agent
    public const string Attached = "attached";
    public const string ConsentResult = "consent_result";
    public const string StepResult = "step_result";
    public const string StaffTokenRequest = "staff_token_request";
    /// <summary>The ITCC Support window: switch support on or off, or ask how it is.</summary>
    public const string SupportRequest = "support_request";
    /// <summary>10 Dec 2026 (agent 0.6.0+): how this PC stands (pending, local only or in Mikroserv cloud) and "Add to Mikroserv cloud".</summary>
    public const string CloudRequest = "cloud_request";
    public const string CloudState = "cloud_state";
    // both ways
    public const string Ping = "ping";
    public const string Pong = "pong";
}

public static class ConsentAnswers
{
    public const string Allow = "allow";
    public const string Deny = "deny";
    public const string Timeout = "timeout";
    /// <summary>Nobody could be asked (no user signed in, no helper, or the helper left / answered with a bad proof).</summary>
    public const string NoUser = "no_user";
}

/// <summary>The pages a staff token can open: help = "Fix a problem", install = "Install an app", device = "My PC", app = the ITCC app
/// (chat with the AI technician and this PC's health, 10 Dec 2026; an older server answers 400 for it).</summary>
public static class StaffPages
{
    public static readonly IReadOnlyList<string> All = ["help", "install", "device", "app"];
}

/// <summary>support_request actions: on (with minutes and an optional note), off, status.</summary>
public static class SupportActions
{
    public const string On = "on";
    public const string Off = "off";
    public const string Status = "status";
    public static readonly IReadOnlyList<string> All = [On, Off, Status];
    public const int MinMinutes = 15;
    public const int MaxMinutes = 720;
    public const int MaxNote = 300;
}

/// <summary>cloud_request actions (10 Dec 2026): status = how this PC stands; join = ask to be added to Mikroserv cloud.</summary>
public static class CloudActions
{
    public const string Status = "status";
    public const string Join = "join";
    public const int MaxField = 80;
    /// <summary>The first agent version that understands cloud_request (an older one would drop the helper's pipe).</summary>
    public static readonly Version FirstAgent = new(0, 6, 0);
}

/// <summary>One pipe message. Only the fields of its type are set (see HelperMessages.Fields); null fields are left out.</summary>
public sealed class HelperMessage
{
    public string Type { get; set; } = "";
    public string? Id { get; set; }
    // hello
    public string? Nonce { get; set; }
    public string? ServerUrl { get; set; }
    public long? DeviceId { get; set; }
    public string? AgentVersion { get; set; }
    // attached
    public string? Sid { get; set; }
    public string? Username { get; set; }
    public string? DisplayName { get; set; }
    public int? SessionId { get; set; }
    public string? HelperVersion { get; set; }
    public string? Hmac { get; set; }
    // consent, notify
    public string? Title { get; set; }
    public string? Text { get; set; }
    public int? TimeoutS { get; set; }
    // consent_result
    public string? Answer { get; set; }
    public string? At { get; set; }
    // run_user_step
    public string? ToolName { get; set; }
    public string? ToolVersion { get; set; }
    public string? Script { get; set; }
    public string? ScriptSha256 { get; set; }
    public string? ParamsJson { get; set; }
    // step_result
    public int? ExitCode { get; set; }
    public string? Stdout { get; set; }
    public string? Stderr { get; set; }
    public bool? StdoutTruncated { get; set; }
    public bool? StderrTruncated { get; set; }
    public string? ResultJson { get; set; }
    public bool? TimedOut { get; set; }
    public long? DurationMs { get; set; }
    public string? Error { get; set; }
    // staff_token_request, staff_token
    public string? Page { get; set; }
    public string? Url { get; set; }
    public string? ExpiresAt { get; set; }
    // support_request, support_state (10 Dec 2026)
    public string? Action { get; set; }
    public int? Minutes { get; set; }
    public string? Note { get; set; }
    public bool? On { get; set; }
    public string? Since { get; set; }
    public string? Until { get; set; }
    public string? By { get; set; }
    public bool? Required { get; set; }
    // cloud_request, cloud_state (10 Dec 2026)
    public string? Person { get; set; }
    public string? Contact { get; set; }
    public string? DeviceStatus { get; set; }
    public bool? Cloud { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(HelperMessage))]
public sealed partial class HelperJson : JsonSerializerContext
{
    /// <summary>How frames are written: compact, non-ASCII kept as UTF-8 (a local pipe, not HTML), control characters escaped.</summary>
    public static readonly JsonSerializerOptions WireOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

public static partial class HelperMessages
{
    public const int MaxTitle = 200;
    public const int MaxConsentText = 4000;
    public const int MaxNotifyText = 1000;
    public const int MaxName = 256;
    public const int MinConsentTimeoutS = 10;
    public const int MaxConsentTimeoutS = 600;
    public const int MinStepTimeoutS = 5;
    public const int MaxStepTimeoutS = 7200;

    private static readonly IReadOnlySet<string> FromAgent = new HashSet<string>(StringComparer.Ordinal)
        { HelperTypes.Hello, HelperTypes.Consent, HelperTypes.Notify, HelperTypes.RunUserStep, HelperTypes.StaffToken, HelperTypes.SupportState, HelperTypes.CloudState, HelperTypes.Ping, HelperTypes.Pong };
    private static readonly IReadOnlySet<string> FromHelper = new HashSet<string>(StringComparer.Ordinal)
        { HelperTypes.Attached, HelperTypes.ConsentResult, HelperTypes.StepResult, HelperTypes.StaffTokenRequest, HelperTypes.SupportRequest, HelperTypes.CloudRequest, HelperTypes.Ping, HelperTypes.Pong };

    /// <summary>The fields each message type may carry (besides "type").</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Fields = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
    {
        [HelperTypes.Hello] = Set("nonce", "server_url", "device_id", "agent_version"),
        [HelperTypes.Attached] = Set("sid", "username", "display_name", "session_id", "helper_version", "hmac"),
        [HelperTypes.Consent] = Set("id", "title", "text", "timeout_s"),
        [HelperTypes.ConsentResult] = Set("id", "answer", "at", "hmac"),
        [HelperTypes.Notify] = Set("title", "text"),
        [HelperTypes.RunUserStep] = Set("id", "tool_name", "tool_version", "script", "script_sha256", "params_json", "timeout_s"),
        [HelperTypes.StepResult] = Set("id", "exit_code", "stdout", "stderr", "stdout_truncated", "stderr_truncated", "result_json", "timed_out", "duration_ms", "error"),
        [HelperTypes.StaffTokenRequest] = Set("id", "page"),
        [HelperTypes.StaffToken] = Set("id", "url", "expires_at", "error"),
        [HelperTypes.SupportRequest] = Set("id", "action", "minutes", "note"),
        [HelperTypes.SupportState] = Set("id", "on", "since", "until", "by", "note", "required", "error"),
        [HelperTypes.CloudRequest] = Set("id", "action", "person", "contact", "note"),
        [HelperTypes.CloudState] = Set("id", "device_status", "cloud", "error"),
        [HelperTypes.Ping] = Set("id"),
        [HelperTypes.Pong] = Set("id"),
    };

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.Ordinal);

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")] private static partial Regex IdPattern();
    [GeneratedRegex("^S-1-[0-9]{1,14}(-[0-9]{1,10}){1,15}$")] private static partial Regex SidPattern();
    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex HexPattern();
    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")] private static partial Regex NoncePattern();
    [GeneratedRegex("^[A-Za-z0-9._+-]{1,40}$")] private static partial Regex VersionPattern();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")] private static partial Regex ToolNamePattern();

    public static bool IsSafeId(string? id) => id is not null && IdPattern().IsMatch(id);
    public static bool IsSid(string? sid) => sid is { Length: <= 184 } && SidPattern().IsMatch(sid);

    /// <summary>A message as the JSON object of its frame.</summary>
    public static JsonObject ToJson(HelperMessage message) =>
        JsonSerializer.SerializeToNode(message, HelperJson.Default.HelperMessage)!.AsObject();

    /// <summary>
    /// Checks a frame and turns it into a message. <paramref name="fromHelper"/> = the frame came from the helper (the agent
    /// reading); false = from the agent (the helper reading). Throws HelperProtocolException when anything is wrong.
    /// </summary>
    public static HelperMessage Parse(JsonObject frame, bool fromHelper)
    {
        if (frame["type"] is not JsonValue tv || tv.GetValueKind() != JsonValueKind.String) throw Bad("a message needs a type");
        var type = tv.GetValue<string>();
        if (!(fromHelper ? FromHelper : FromAgent).Contains(type)) throw Bad($"'{Short(type)}' is not a message the {(fromHelper ? "helper" : "agent")} may send");
        var allowed = Fields[type];
        foreach (var (key, _) in frame)
        {
            if (key != "type" && !allowed.Contains(key)) throw Bad($"{type}: field '{Short(key)}' is not allowed");
        }
        HelperMessage m;
        try
        {
            m = frame.Deserialize(HelperJson.Default.HelperMessage) ?? throw Bad($"{type}: empty");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw Bad($"{type}: a field has the wrong kind of value ({e.Message})");
        }
        Check(m);
        return m;
    }

    private static void Check(HelperMessage m)
    {
        switch (m.Type)
        {
            case HelperTypes.Hello:
                Require(m.Nonce is not null && NoncePattern().IsMatch(m.Nonce), "nonce must be 32 random bytes in base64url");
                Require(Uri.TryCreate(m.ServerUrl, UriKind.Absolute, out var server) && (server.Scheme == Uri.UriSchemeHttps || server.Scheme == Uri.UriSchemeHttp), "server_url must be an http(s) address");
                Require(m.DeviceId is > 0, "device_id must be a positive number");
                Require(m.AgentVersion is not null && VersionPattern().IsMatch(m.AgentVersion), "agent_version must be plain version text");
                break;
            case HelperTypes.Attached:
                Require(IsSid(m.Sid), "sid must be a Windows SID (S-1-...)");
                Require(PlainText(m.Username, 1, MaxName), $"username must be 1..{MaxName} characters without control characters");
                Require(m.DisplayName is null || PlainText(m.DisplayName, 0, MaxName), $"display_name must be at most {MaxName} characters without control characters");
                Require(m.SessionId is >= 1 and <= 65535, "session_id must be a user session (1..65535)");
                Require(m.HelperVersion is not null && VersionPattern().IsMatch(m.HelperVersion), "helper_version must be plain version text");
                Require(m.Hmac is not null && HexPattern().IsMatch(m.Hmac), "hmac must be 64 lowercase hex characters");
                break;
            case HelperTypes.Consent:
                RequireId(m);
                Require(PlainText(m.Title, 1, MaxTitle), $"title must be 1..{MaxTitle} characters");
                Require(Text(m.Text, 1, MaxConsentText), $"text must be 1..{MaxConsentText} characters");
                Require(m.TimeoutS is >= MinConsentTimeoutS and <= MaxConsentTimeoutS, $"timeout_s must be {MinConsentTimeoutS}..{MaxConsentTimeoutS}");
                break;
            case HelperTypes.ConsentResult:
                RequireId(m);
                Require(m.Answer is ConsentAnswers.Allow or ConsentAnswers.Deny or ConsentAnswers.Timeout, "answer must be allow, deny or timeout");
                Require(m.At is { Length: <= 40 } && DateTimeOffset.TryParse(m.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _), "at must be a date");
                Require(m.Hmac is not null && HexPattern().IsMatch(m.Hmac), "hmac must be 64 lowercase hex characters");
                break;
            case HelperTypes.Notify:
                Require(PlainText(m.Title, 1, MaxTitle), $"title must be 1..{MaxTitle} characters");
                Require(Text(m.Text, 1, MaxNotifyText), $"text must be 1..{MaxNotifyText} characters");
                break;
            case HelperTypes.RunUserStep:
                RequireId(m);
                Require(m.ToolName is not null && ToolNamePattern().IsMatch(m.ToolName), "tool_name must be plain [A-Za-z0-9._-] text");
                Require(m.ToolVersion is not null && ToolNamePattern().IsMatch(m.ToolVersion), "tool_version must be plain [A-Za-z0-9._-] text");
                Require(m.Script is { Length: > 0 }, "script must not be empty");
                Require(m.ScriptSha256 is not null && HexPattern().IsMatch(m.ScriptSha256), "script_sha256 must be 64 lowercase hex characters");
                Require(m.ParamsJson is { Length: > 0 }, "params_json must be a JSON object");
                Require(m.TimeoutS is >= MinStepTimeoutS and <= MaxStepTimeoutS, $"timeout_s must be {MinStepTimeoutS}..{MaxStepTimeoutS}");
                break;
            case HelperTypes.StepResult:
                RequireId(m);
                Require(m.TimedOut is not null, "timed_out is required");
                Require(m.DurationMs is null or >= 0, "duration_ms must not be negative");
                Require(m.Error is null || m.Error.Length <= 2000, "error must be at most 2000 characters");
                Require(m.TimedOut != true || m.ExitCode is null, "a step that timed out has no exit code");
                break;
            case HelperTypes.StaffTokenRequest:
                RequireId(m);
                Require(m.Page is not null && StaffPages.All.Contains(m.Page), "page must be help, install, device or app");
                break;
            case HelperTypes.StaffToken:
                RequireId(m);
                Require((m.Url is null) != (m.Error is null), "staff_token carries a url or an error");
                Require(m.Url is null || Uri.TryCreate(m.Url, UriKind.Absolute, out _), "url must be an absolute address");
                Require(m.Error is null || m.Error.Length <= 500, "error must be at most 500 characters");
                Require(m.ExpiresAt is null || m.ExpiresAt.Length <= 40, "expires_at must be at most 40 characters");
                break;
            case HelperTypes.SupportRequest:
                RequireId(m);
                Require(m.Action is not null && SupportActions.All.Contains(m.Action), "action must be on, off or status");
                Require(m.Minutes is null || (m.Action == SupportActions.On && m.Minutes is >= SupportActions.MinMinutes and <= SupportActions.MaxMinutes),
                    $"minutes ({SupportActions.MinMinutes}..{SupportActions.MaxMinutes}) only with action on");
                Require(m.Note is null || (m.Action == SupportActions.On && Text(m.Note, 0, SupportActions.MaxNote)), $"note (at most {SupportActions.MaxNote} characters) only with action on");
                break;
            case HelperTypes.SupportState:
                Require(m.Id is null || IsSafeId(m.Id), "id must be plain [A-Za-z0-9._-] text of 1..64 characters");
                Require(m.On is not null && m.Required is not null, "on and required are needed");
                Require(m.Since is null || m.Since.Length <= 40, "since must be at most 40 characters");
                Require(m.Until is null || m.Until.Length <= 40, "until must be at most 40 characters");
                Require(m.By is null || PlainText(m.By, 0, MaxName), $"by must be at most {MaxName} characters");
                Require(m.Note is null || Text(m.Note, 0, SupportActions.MaxNote), $"note must be at most {SupportActions.MaxNote} characters");
                Require(m.Error is null || m.Error.Length <= 500, "error must be at most 500 characters");
                break;
            case HelperTypes.CloudRequest:
                RequireId(m);
                Require(m.Action is CloudActions.Status or CloudActions.Join, "action must be status or join");
                Require(m.Action == CloudActions.Join || (m.Person is null && m.Contact is null && m.Note is null), "person, contact and note only with join");
                Require(m.Person is null || PlainText(m.Person, 0, CloudActions.MaxField), $"person must be at most {CloudActions.MaxField} characters");
                Require(m.Contact is null || PlainText(m.Contact, 0, CloudActions.MaxField), $"contact must be at most {CloudActions.MaxField} characters");
                Require(m.Note is null || Text(m.Note, 0, SupportActions.MaxNote), $"note must be at most {SupportActions.MaxNote} characters");
                break;
            case HelperTypes.CloudState:
                RequireId(m);
                Require((m.Error is null) == (m.DeviceStatus is not null && m.Cloud is not null), "cloud_state carries device_status and cloud, or an error");
                Require(m.DeviceStatus is null or "pending" or "active" or "blocked" or "retired", "device_status must be pending, active, blocked or retired");
                Require(m.Error is null || m.Error.Length <= 500, "error must be at most 500 characters");
                break;
            case HelperTypes.Ping:
            case HelperTypes.Pong:
                RequireId(m);
                break;
        }
    }

    private static void RequireId(HelperMessage m) => Require(IsSafeId(m.Id), "id must be plain [A-Za-z0-9._-] text of 1..64 characters");

    private static void Require(bool ok, string what)
    {
        if (!ok) throw Bad(what);
    }

    /// <summary>One line of text: within the length, no control characters at all.</summary>
    public static bool PlainText(string? s, int min, int max) => s is not null && s.Length >= min && s.Length <= max && !s.Any(char.IsControl);

    /// <summary>Text that may have line breaks and tabs, but no other control characters.</summary>
    public static bool Text(string? s, int min, int max) => s is not null && s.Length >= min && s.Length <= max && !s.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    private static HelperProtocolException Bad(string what) => new($"bad message: {what}");

    private static string Short(string s) => s.Length > 40 ? s[..40] : s;
}
