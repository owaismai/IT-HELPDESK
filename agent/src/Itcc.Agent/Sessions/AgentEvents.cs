// Helper, consent and update events for the server's timeline (POST /agent/v1/events {events:[{kind, at, data}]}): helper_attached,
// helper_detached, consent_shown, consent_answered, agent_update. Best effort: events wait in a bounded queue (oldest dropped past 500)
// and are sent in batches of up to 50; a server that has no such route yet (404) or refuses a batch drops it with one log
// line, an unreachable server keeps it for the next flush. Sending never holds up a job for long (two tries).
using System.Globalization;
using System.Text.Json.Nodes;
using Itcc.Agent.Api;
using Itcc.Shared;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

public static class AgentEventKinds
{
    public const string HelperAttached = "helper_attached";
    public const string HelperDetached = "helper_detached";
    public const string ConsentShown = "consent_shown";
    public const string ConsentAnswered = "consent_answered";
    /// <summary>How a self-update ended: {from, to, result: committed | rolled_back, reason?, at} (Runtime/AgentUpdateEvents).</summary>
    public const string AgentUpdate = "agent_update";
}

public sealed class AgentEvents(ApiClient api, IClock clock, ILogger logger)
{
    public const int MaxQueued = 500;
    public const int BatchSize = 50;
    private readonly Queue<AgentEvent> _queue = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);
    private bool _saidNoRoute;

    public int Queued { get { lock (_queue) return _queue.Count; } }

    public void Enqueue(string kind, JsonObject data)
    {
        lock (_queue)
        {
            while (_queue.Count >= MaxQueued) _queue.Dequeue();
            _queue.Enqueue(new AgentEvent { Kind = kind, At = clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), Data = data });
        }
    }

    /// <summary>Sends what is queued. Never throws for the server's answers (only when <paramref name="ct"/> is cancelled).</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        await _flushing.WaitAsync(ct);
        try
        {
            while (true)
            {
                List<AgentEvent> batch;
                lock (_queue) batch = [.. _queue.Take(BatchSize)];
                if (batch.Count == 0) return;
                ApiResult r;
                try
                {
                    r = await api.PostEventsAsync(new AgentEventsRequest { Events = batch }, ct);
                }
                catch (Exception e) when (e is ServerUnavailableException or InvalidOperationException)
                {
                    logger.LogDebug("Events not sent ({Error}); kept for later", e.Message);
                    return;
                }
                if (!r.IsSuccess)
                {
                    if (r.Status == 404)
                    {
                        if (!_saidNoRoute) logger.LogInformation("The server has no /agent/v1/events route yet; helper and consent events are dropped");
                        _saidNoRoute = true;
                    }
                    else logger.LogWarning("Events refused ({Status} {Code}); {Count} dropped", r.Status, r.Error?.Code, batch.Count);
                }
                lock (_queue)
                {
                    for (var i = 0; i < batch.Count && _queue.Count > 0; i++) _queue.Dequeue();
                }
            }
        }
        finally
        {
            _flushing.Release();
        }
    }
}
