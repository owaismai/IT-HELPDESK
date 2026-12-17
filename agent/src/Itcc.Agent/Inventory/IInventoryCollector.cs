// One inventory section (os, hardware, disks, network, apps, services, updates, security, printers, users) and how a
// value that could not be read is reported: as "not measured" with a reason, never as a guess.
using System.Text.Json.Nodes;

namespace Itcc.Agent.Inventory;

public interface IInventoryCollector
{
    /// <summary>The section name the server knows (InventorySections.All).</summary>
    string Section { get; }

    /// <summary>
    /// The section's data. Return null only when the section must not be sent at all this time (e.g. users, where an
    /// empty list would tell the server every profile is gone); anything partly unreadable is marked with NotMeasured.
    /// </summary>
    JsonObject? Collect(CancellationToken ct);
}

public static class NotMeasured
{
    /// <summary>{ "not_measured": true, "reason": "..." }: the honest answer when a value could not be read.</summary>
    public static JsonObject Because(string reason) => new() { ["not_measured"] = true, ["reason"] = reason };
}
