// The agent's own settings and state, kept in state/agent.json under the data folder (C:\ProgramData\ITCC on Windows):
// which server, which environment, the device id after enrolment, the pinned server signing key and the intervals the
// server asked for. Nothing secret is in it (the device key is in keys\, protected separately).
using System.Text.Json;
using Itcc.Shared.Protocol;

namespace Itcc.Shared.Config;

public sealed class AgentSettings
{
    public const int DefaultHeartbeatS = 60;
    public const int DefaultPollWaitS = 25;
    public const int DefaultInventoryIntervalS = 900;

    public string ServerUrl { get; set; } = "";
    /// <summary>prod | staging | dev.</summary>
    public string Env { get; set; } = "prod";
    public string DataDir { get; set; } = "";
    public string ProgramDir { get; set; } = "";
    public int HeartbeatS { get; set; } = DefaultHeartbeatS;
    public int PollWaitS { get; set; } = DefaultPollWaitS;
    /// <summary>How often the full inventory is collected again (local setting).</summary>
    public int InventoryIntervalS { get; set; } = DefaultInventoryIntervalS;
    public long? DeviceId { get; set; }
    /// <summary>dpapi | software (tpm later): which key store holds the device key.</summary>
    public string? KeyType { get; set; }
    /// <summary>pending | active | blocked | retired, as the server last said.</summary>
    public string? DeviceStatus { get; set; }
    public string? EnrolledAt { get; set; }
    /// <summary>10 Dec 2026: this PC asked to be added to Mikroserv cloud (the setup's choice, or later from the app); null/false = local only.</summary>
    public bool? CloudRequested { get; set; }
    public string? RetiredAt { get; set; }
    /// <summary>The server's manifest signing key, pinned the first time it is fetched (or at enrolment).</summary>
    public string? SigningKeyId { get; set; }
    public string? SigningKeyPem { get; set; }
    public long? ManifestVersion { get; set; }
    public string? ManifestCheckedAt { get; set; }

    public bool IsEnrolled => DeviceId is > 0;

    /// <summary>
    /// Takes the intervals the server sent in a heartbeat answer, kept within sane bounds so a mistaken server value can
    /// never turn the agent into a tight loop. Returns true when anything changed.
    /// </summary>
    public bool ApplyServerConfig(AgentConfig? config)
    {
        if (config is null) return false;
        var heartbeat = config.HeartbeatS is { } h ? Math.Clamp(h, 15, 3600) : HeartbeatS;
        var poll = config.PollWaitS is { } p ? Math.Clamp(p, 5, 120) : PollWaitS;
        var changed = heartbeat != HeartbeatS || poll != PollWaitS;
        HeartbeatS = heartbeat;
        PollWaitS = poll;
        return changed;
    }

    public AgentSettings Clone() => JsonSerializer.Deserialize(JsonSerializer.Serialize(this, StateJson.Default.AgentSettings), StateJson.Default.AgentSettings)!;
}

/// <summary>Loads and saves <see cref="AgentSettings"/> (atomic write) and serialises access between the agent's loops.</summary>
public sealed class SettingsStore
{
    private readonly object _gate = new();
    private AgentSettings _current;

    public string FilePath { get; }

    public SettingsStore(string filePath, AgentSettings? initial = null)
    {
        FilePath = filePath;
        _current = initial ?? Load(filePath) ?? new AgentSettings();
    }

    /// <summary>A copy of the current settings (safe to read while another loop saves).</summary>
    public AgentSettings Snapshot()
    {
        lock (_gate) return _current.Clone();
    }

    /// <summary>Changes the settings and writes them to disk in one step.</summary>
    public AgentSettings Update(Action<AgentSettings> change)
    {
        lock (_gate)
        {
            var next = _current.Clone();
            change(next);
            Save(FilePath, next);
            _current = next;
            return next.Clone();
        }
    }

    /// <summary>Reads the file again (another process, e.g. `itcc-agent enrol`, may have changed it).</summary>
    public AgentSettings Reload()
    {
        lock (_gate)
        {
            _current = Load(FilePath) ?? _current;
            return _current.Clone();
        }
    }

    public static AgentSettings? Load(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        var json = File.ReadAllText(filePath);
        return JsonSerializer.Deserialize(json, StateJson.Default.AgentSettings)
            ?? throw new InvalidDataException($"{filePath} is empty or not settings JSON");
    }

    public static void Save(string filePath, AgentSettings settings) =>
        AtomicFile.WriteAllText(filePath, JsonSerializer.Serialize(settings, StateJson.Default.AgentSettings));
}
