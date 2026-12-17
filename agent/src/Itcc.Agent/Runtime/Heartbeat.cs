// The heartbeat loop: every heartbeat_s seconds tell the server how the PC is and the hash of each inventory section it
// holds; the server answers with the PC's status, the sections it wants (sent straight away), its intervals and the
// manifest version. On battery (a battery that is not charging) it beats every 120 s instead, to spare the battery (never
// faster than the server's own interval). Every accepted heartbeat is recorded in state/last_ok_heartbeat for ITCC Host, and is followed by a look
// at how the last self-update ended (AgentUpdateEvents: versions/rollback.json, committed.json).
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed class Heartbeat(ApiClient api, SettingsStore settings, InventoryService inventory, IStatusProvider status,
    StateFiles state, ManifestSync manifest, IClock clock, ILogger logger, Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<CancellationToken, Task>? afterBeat = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private bool _firstLogged;
    private HeartbeatStatus? _lastStatus;

    /// <summary>Called with every accepted heartbeat answer (ITCC Support follows the server's support state, 10 Dec 2026).</summary>
    public Action<HeartbeatResponse>? OnAnswer { get; set; }

    /// <summary>Seconds between heartbeats on battery (Phase 2).</summary>
    public const int OnBatteryS = 120;

    /// <summary>
    /// The wait before the next heartbeat: the configured interval (server value, clamped 15..3600 s), or at least 120 s when the
    /// last status says the PC runs on its battery (status.battery present and charging false). Unknown charging = mains.
    /// </summary>
    public static TimeSpan IntervalFor(int configuredS, HeartbeatStatus? status) =>
        TimeSpan.FromSeconds(status?.Battery is { Charging: false } ? Math.Max(configuredS, OnBatteryS) : configuredS);

    /// <summary>One heartbeat and whatever it asks for (inventory sections, manifest). Throws DeviceRetiredException on 410.</summary>
    public async Task<HeartbeatResponse> BeatOnceAsync(CancellationToken ct)
    {
        var s = settings.Snapshot();
        inventory.CollectIfDue(TimeSpan.FromSeconds(Math.Max(60, s.InventoryIntervalS)), ct);
        var request = new HeartbeatRequest { Status = status.Current(), InventoryHashes = inventory.Hashes() };
        _lastStatus = request.Status;
        var answer = await api.HeartbeatAsync(request, ct);
        state.WriteLastOkHeartbeat(clock.UtcNow);
        try { OnAnswer?.Invoke(answer); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { logger.LogDebug("Heartbeat answer hook failed: {Error}", e.Message); }
        if (!_firstLogged)
        {
            _firstLogged = true;
            logger.LogInformation("Heartbeat accepted: this PC is {Status}; heartbeat every {Seconds} s", answer.DeviceStatus, answer.Config?.HeartbeatS ?? s.HeartbeatS);
        }

        var probe = s.Clone();
        var configChanged = probe.ApplyServerConfig(answer.Config);
        if (configChanged || s.DeviceStatus != answer.DeviceStatus)
        {
            if (s.DeviceStatus != answer.DeviceStatus) logger.LogInformation("The server says this PC is {Status}", answer.DeviceStatus);
            settings.Update(x => { x.DeviceStatus = answer.DeviceStatus; x.ApplyServerConfig(answer.Config); });
        }

        if (answer.DeviceStatus == DeviceStatuses.Active)
        {
            foreach (var section in answer.WantSections) await SendSectionAsync(section, ct);
            await manifest.SyncAsync(answer.ManifestVersion, ct);
        }
        // After an accepted heartbeat (the one that lets ITCC Host commit a new version): report how a self-update ended.
        if (afterBeat is not null)
        {
            try { await afterBeat(ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger.LogWarning("Agent update events not checked: {Error}", e.Message);
            }
        }
        return answer;
    }

    private async Task SendSectionAsync(string section, CancellationToken ct)
    {
        var held = inventory.Get(section);
        if (held is null)
        {
            logger.LogInformation("Server wants inventory section {Section}, which this PC could not read; skipped", section);
            return;
        }
        try
        {
            await api.PostInventoryAsync(new InventoryRequest { Section = section, Hash = held.Hash, Data = held.Data }, ct);
            logger.LogInformation("Sent inventory section {Section} ({Hash})", section, held.Hash[..12]);
        }
        catch (ApiException e) when (e is not DeviceRetiredException)
        {
            logger.LogWarning("Inventory section {Section} not accepted: {Error}", section, e.Message);
        }
    }

    /// <summary>Runs until cancelled or the PC is retired (DeviceRetiredException is passed on to the caller).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var refusals = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await BeatOnceAsync(ct);
                refusals = 0;
                wait = IntervalFor(settings.Snapshot().HeartbeatS, _lastStatus);
            }
            catch (ApiException e) when (e is not DeviceRetiredException)
            {
                // bad_signature, unknown_device and other refusals: keep trying, more slowly each time, and say so.
                refusals++;
                wait = Backoff.Delay(refusals + 3, Random.Shared);
                logger.LogError("Heartbeat refused: {Error}. Trying again in {Seconds:0} s", e.Message, wait.TotalSeconds);
            }
            await _delay(wait, ct);
        }
    }
}
