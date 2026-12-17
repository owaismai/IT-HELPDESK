// Old agent versions are removed (10 Dec 2026, "make the program much smaller"): every self-update left its whole build in
// <ProgramDir>\versions\<v>\ for good, so a PC kept every version it ever ran. Ten minutes after it starts, once ITCC Host has
// kept the running version (current.json has trial false) and no update is waiting (no pending.json), the agent deletes every
// version folder except the current one, the one it runs from, and the previous one (what a rollback would need), plus
// staging folders left by an interrupted download. A folder in use (a file locked) stays and goes at a later start.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Itcc.Shared.Config;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public static partial class VersionFolders
{
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+){1,3}$")]
    private static partial Regex PlainVersion();

    /// <summary>The names under versions\ to delete; none while the host is trying a version or an update is pending.</summary>
    public static IReadOnlyList<string> ToDelete(IEnumerable<string> folders, string? current, string? previous, bool trial, bool pending, string? running)
    {
        if (current is null || trial || pending) return [];
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        if (previous is not null) keep.Add(previous);
        if (running is not null) keep.Add(running);
        return folders.Where(f => (PlainVersion().IsMatch(f) && !keep.Contains(f)) || f.StartsWith(".staging-", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    /// <summary>Deletes what ToDelete names; returns the folders removed.</summary>
    public static IReadOnlyList<string> Prune(string versionsDir, string? running, ILogger logger)
    {
        if (!Directory.Exists(versionsDir)) return [];
        JsonNode? cur = null;
        try { cur = JsonNode.Parse(File.ReadAllText(Path.Combine(versionsDir, "current.json"))); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return []; }
        var names = Directory.GetDirectories(versionsDir).Select(Path.GetFileName).OfType<string>();
        var doomed = ToDelete(names, (string?)cur?["version"], (string?)cur?["previous"], cur?["trial"] is JsonValue t && t.GetValue<bool>(),
            File.Exists(Path.Combine(versionsDir, "pending.json")), running);
        var removed = new List<string>();
        foreach (var name in doomed)
        {
            try { Directory.Delete(Path.Combine(versionsDir, name), recursive: true); removed.Add(name); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logger.LogInformation("Old agent version {Name} not removed yet: {Message}", name, e.Message); }
        }
        if (removed.Count > 0) logger.LogInformation("Removed old agent versions: {Names}", string.Join(", ", removed));
        return removed;
    }

    /// <summary>On an installed PC: prune once, ten minutes after the start.</summary>
    public static void PruneLater(AgentPaths paths, ILogger logger, CancellationToken ct)
    {
        if (!StartMenuEntry.IsInstalledLayout(paths, AppContext.BaseDirectory)) return;
        var running = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(Delay, ct); } catch (OperationCanceledException) { return; }
            try { Prune(paths.Versions, running, logger); }
            catch (Exception e) { logger.LogWarning("Old agent versions not pruned: {Message}", e.Message); }
        }, ct);
    }
}
