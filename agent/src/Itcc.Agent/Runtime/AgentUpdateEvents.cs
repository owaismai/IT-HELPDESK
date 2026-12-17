// Tells the server how a self-update ended (event agent_update, POST /agent/v1/events): ITCC Host writes
// versions\rollback.json {from, to, reason, at} when it goes back to the previous version (the agent then running is the
// old one) and versions\committed.json {version, previous, at} when the new version sent its first accepted heartbeat. The
// agent checks both after every accepted heartbeat and sends each record once: {from, to, result: "rolled_back", reason,
// at} or {from, to, result: "committed", at}. What it has sent is remembered in state\agent_update_events.json, written
// only once the event queue has been sent (or dropped by a server without the route); records older than 7 days are only
// remembered, not sent (an old rollback found by a newly installed agent is not news).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Sessions;
using Itcc.Shared;
using Itcc.Shared.Config;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed class AgentUpdateEvents(AgentPaths paths, AgentEvents events, IClock clock, ILogger logger)
{
    public static readonly TimeSpan TooOld = TimeSpan.FromDays(7);
    private readonly Dictionary<string, string> _queued = new(StringComparer.Ordinal);

    public string StateFile => Path.Combine(paths.State, "agent_update_events.json");
    public string RollbackFile => Path.Combine(paths.Versions, "rollback.json");
    public string CommittedFile => Path.Combine(paths.Versions, "committed.json");

    /// <summary>Queues and sends the rollback / commit records not sent yet. Never throws for the server's answers.</summary>
    public async Task ReportAsync(CancellationToken ct)
    {
        var sent = Load();
        var changed = false;
        if (AgentUpdater.ReadJson(RollbackFile) is { } rb && Text(rb["at"]) is { } rbAt && Text(sent["rollback_at"]) != rbAt && !_queued.ContainsKey("rollback_at"))
        {
            changed |= Queue("rollback_at", rbAt, new JsonObject
            {
                ["from"] = Text(rb["from"]), ["to"] = Text(rb["to"]), ["result"] = "rolled_back", ["reason"] = Text(rb["reason"]), ["at"] = rbAt,
            });
        }
        if (AgentUpdater.ReadJson(CommittedFile) is { } cm && Text(cm["at"]) is { } cmAt && Text(sent["committed_at"]) != cmAt && !_queued.ContainsKey("committed_at"))
        {
            changed |= Queue("committed_at", cmAt, new JsonObject
            {
                ["from"] = Text(cm["previous"]), ["to"] = Text(cm["version"]), ["result"] = "committed", ["at"] = cmAt,
            });
        }
        if (_queued.Count == 0) return;
        if (changed) await events.FlushAsync(ct);
        if (events.Queued > 0) return;                       // not sent yet (server unreachable): kept for the next heartbeat
        foreach (var (key, at) in _queued) sent[key] = at;
        _queued.Clear();
        AtomicFile.WriteAllText(StateFile, sent.ToJsonString());
    }

    /// <summary>Queues one event unless the record is too old to be news. Returns whether something was queued for sending.</summary>
    private bool Queue(string key, string at, JsonObject data)
    {
        _queued[key] = at;
        if (DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)
            && clock.UtcNow - when > TooOld)
        {
            logger.LogInformation("Agent update record from {At} is older than {Days} days; not reported", at, TooOld.TotalDays);
            return false;
        }
        logger.LogInformation("Reporting agent update: {Result} {From} -> {To}", (string?)data["result"], (string?)data["from"], (string?)data["to"]);
        events.Enqueue(AgentEventKinds.AgentUpdate, data);
        return true;
    }

    private JsonObject Load()
    {
        try
        {
            return File.Exists(StateFile) ? JsonNode.Parse(File.ReadAllText(StateFile)) as JsonObject ?? new JsonObject() : new JsonObject();
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return new JsonObject();
        }
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
