// Collects the inventory sections, keeps the last copy of each with its hash (sha256 of canonical JSON, what the
// heartbeat reports), and gives a section's data when the server asks for it. A collector that throws yields a
// "not measured" section instead of stopping the others.
using System.Text.Json.Nodes;
using Itcc.Shared;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Inventory;

public sealed record InventorySection(string Section, JsonObject Data, string Hash, DateTimeOffset CollectedAt);

public sealed class InventoryService(IEnumerable<IInventoryCollector> collectors, IClock clock, ILogger logger)
{
    private readonly IReadOnlyList<IInventoryCollector> _collectors = collectors.ToList();
    private readonly object _gate = new();
    private Dictionary<string, InventorySection> _sections = new(StringComparer.Ordinal);
    private DateTimeOffset? _collectedAt;

    public DateTimeOffset? LastCollectedAt { get { lock (_gate) return _collectedAt; } }

    /// <summary>The hash of every section held (empty before the first collection).</summary>
    public Dictionary<string, string> Hashes()
    {
        lock (_gate) return _sections.Values.ToDictionary(s => s.Section, s => s.Hash, StringComparer.Ordinal);
    }

    public InventorySection? Get(string section)
    {
        lock (_gate) return _sections.GetValueOrDefault(section);
    }

    /// <summary>Collects every section now. Sections whose collector returned null keep their previous copy, if any.</summary>
    public IReadOnlyDictionary<string, InventorySection> CollectAll(CancellationToken ct)
    {
        var next = new Dictionary<string, InventorySection>(StringComparer.Ordinal);
        Dictionary<string, InventorySection> previous;
        lock (_gate) previous = _sections;
        foreach (var collector in _collectors)
        {
            ct.ThrowIfCancellationRequested();
            JsonObject? data;
            try
            {
                data = collector.Collect(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Inventory section {Section} could not be read: {Error}", collector.Section, e.Message);
                data = collector.Section == "users" ? null : NotMeasured.Because($"collector failed: {e.GetType().Name}: {e.Message}");
            }
            if (data is null)
            {
                if (previous.TryGetValue(collector.Section, out var kept)) next[collector.Section] = kept;
                continue;
            }
            next[collector.Section] = new InventorySection(collector.Section, data, Sha256.OfCanonical(data), clock.UtcNow);
        }
        lock (_gate)
        {
            _sections = next;
            _collectedAt = clock.UtcNow;
        }
        return next;
    }

    /// <summary>Collects again when nothing is held yet or the last collection is older than <paramref name="interval"/>.</summary>
    public bool CollectIfDue(TimeSpan interval, CancellationToken ct)
    {
        var last = LastCollectedAt;
        if (last is not null && clock.UtcNow - last.Value < interval) return false;
        CollectAll(ct);
        return true;
    }
}
