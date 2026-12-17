// Tools of kind "native": built into the agent (C#), no script. diag.inventory_full collects every inventory section at once
// and returns each section's hash plus a short summary (which sections could not be read); sys.agent_update {version}
// downloads the build the signed manifest offers into versions\<version>\ and writes pending.json (Runtime/AgentUpdater),
// after which the runner reports the result and ends the agent so ITCC Host switches; wu.scan / wu.download / wu.install /
// wu.hide / wu.unhide drive the Windows Update Agent (Updates/WindowsUpdateTools.cs). Any other native name is refused as
// unknown_native_tool.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Inventory;
using Itcc.Shared;
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Tools;

/// <summary>
/// Output (an object with ok) when the tool ran; Error ("code: detail") when it did not. Both = it ran and failed, and the
/// output says what happened (e.g. wu.install with per-update results). ExitForUpdate: once the result is reported the agent
/// ends with AgentExitCodes.UpdatePending (sys.agent_update).
/// </summary>
public sealed record NativeOutcome(JsonObject? Output, string? Error, bool ExitForUpdate = false);

public sealed class NativeTools(InventoryService inventory, IClock clock, Runtime.AgentUpdater? updater = null, Updates.WindowsUpdateTools? windowsUpdate = null)
{
    public const string InventoryFull = "diag.inventory_full";
    public const string AgentUpdate = "sys.agent_update";

    public static bool Knows(string name) => name is InventoryFull or AgentUpdate || Updates.WindowsUpdateTools.Knows(name);

    /// <param name="progress">Job progress (percent, message), best effort; null for run-tool.</param>
    public async Task<NativeOutcome> RunAsync(string name, JsonObject parameters, TimeSpan timeout, CancellationToken ct, Func<int, string, Task>? progress = null)
    {
        if (!Knows(name)) return new NativeOutcome(null, $"unknown_native_tool: this agent has no built-in tool {name}");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            if (Updates.WindowsUpdateTools.Knows(name))
            {
                return windowsUpdate is null
                    ? new NativeOutcome(null, "wua_unavailable: Windows Update tools are not set up in this agent")
                    : await windowsUpdate.RunAsync(name, parameters, progress, limit.Token, ct);
            }
            if (name == AgentUpdate)
            {
                return updater is null
                    ? new NativeOutcome(null, "agent_error: self-update is not set up in this agent")
                    : await updater.UpdateAsync(parameters, limit.Token);
            }
            var sections = await Task.Run(() => inventory.CollectAll(limit.Token), limit.Token);
            return new NativeOutcome(Summarise(sections), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new NativeOutcome(null, $"timeout: {name} took longer than {timeout.TotalSeconds:0} s");
        }
    }

    /// <summary>Removes a pending.json sys.agent_update wrote when its result could not be stood behind (so ITCC Host does not switch).</summary>
    public void CancelPendingUpdate() => updater?.CancelPending();

    private JsonObject Summarise(IReadOnlyDictionary<string, InventorySection> sections)
    {
        var hashes = new JsonObject();
        var notMeasured = new JsonArray();
        var missing = new JsonArray();
        foreach (var name in InventorySections.All)
        {
            if (!sections.TryGetValue(name, out var s))
            {
                missing.Add(name);
                continue;
            }
            hashes[name] = s.Hash;
            if (s.Data["not_measured"] is JsonValue v && v.GetValueKind() == JsonValueKind.True) notMeasured.Add(name);
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["collected_at"] = clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["sections"] = hashes,
            ["summary"] = new JsonObject
            {
                ["sections_collected"] = hashes.Count,
                ["sections_not_measured"] = notMeasured,
                ["sections_missing"] = missing,
            },
        };
    }
}
