// Collectors for systems other than Windows (developer runs on Linux) and for tests. On Linux every section says
// honestly that it was not measured; the fixed set used by tests is labelled "source": "test" so it can never be
// mistaken for a real PC.
using System.Text.Json.Nodes;
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Inventory;

public sealed class FixedCollector(string section, Func<JsonObject?> data) : IInventoryCollector
{
    public string Section { get; } = section;
    public JsonObject? Collect(CancellationToken ct) => data();
}

public static class FakeCollectors
{
    /// <summary>Every section "not measured" (this system is not Windows). users carries an empty list, as its schema needs one.</summary>
    public static IReadOnlyList<IInventoryCollector> NotMeasuredHere()
    {
        var reason = $"inventory is collected only on Windows (this is {Environment.OSVersion.Platform})";
        return InventorySections.All.Select(section => (IInventoryCollector)new FixedCollector(section, () =>
        {
            var data = NotMeasured.Because(reason);
            if (section == "users") data["users"] = new JsonArray();
            return data;
        })).ToList();
    }

    /// <summary>A fixed, labelled data set for tests; <paramref name="version"/> changes the os section's content.</summary>
    public static IReadOnlyList<IInventoryCollector> ForTests(Func<string>? version = null)
    {
        version ??= () => "1";
        return InventorySections.All.Select(section => (IInventoryCollector)new FixedCollector(section, () => section switch
        {
            "users" => new JsonObject
            {
                ["source"] = "test",
                ["users"] = new JsonArray(new JsonObject { ["sid"] = "S-1-5-21-1-2-3-1001", ["username"] = "TEST\\user", ["profile_path"] = null, ["is_admin"] = null }),
            },
            "os" => new JsonObject { ["source"] = "test", ["caption"] = "Test OS", ["revision"] = version() },
            _ => new JsonObject { ["source"] = "test", ["section"] = section },
        })).ToList();
    }
}
