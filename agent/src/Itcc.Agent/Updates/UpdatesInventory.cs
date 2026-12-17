// The inventory's "updates" section, and the output of wu.scan (the same shape plus ok, scanned_at and count). The field names
// are the server's contract (itcc/tools/README.md "What the agent sends for Windows Update", read by
// itcc/server/modules/patching/updates.js):
//   pending       = a LIST, one object per missing update, most severe first, at most 50: update_id, title, kb_ids, severity
//                   (WUA's MsrcSeverity: Critical / Important / Moderate / Low, or null), categories, is_downloaded, reboot_required
//                   (InstallationBehavior.RebootBehavior > 0), is_hidden, last_deployment_change_time (UTC ISO), plus the agent's
//                   own extras (sizes, is_mandatory, reboot_behavior, needs_user_input); {not_measured, reason} when no search
//                   result exists (the server then never counts the PC as compliant);
//   last_scan_at  = when the listed search ran (UTC ISO);
//   reboot_required = true / false for the PC (WUA's SystemInfo or the pending-reboot registry keys);
// plus the agent's extras: pending_summary (count, downloaded, by_severity, sizes, listed / truncated, the criteria, a failed
// refresh), reboot_detail ({wua, registry}), hotfixes (Win32_QuickFixEngineering) and the last successful search and install
// Windows itself recorded (Microsoft.Update.AutoUpdate.Results). Anything not read is "not measured" with the reason.
using System.Globalization;
using System.Text.Json.Nodes;
using Itcc.Agent.Inventory;

namespace Itcc.Agent.Updates;

public sealed class UpdatesInventory(UpdateSearchCache cache, Func<JsonNode?> hotfixes)
{
    public const int MaxListed = 50;
    public const int MaxTitle = 200;
    private const string NotWindows = "Windows Update exists only on Windows";

    public UpdateSearchCache Cache => cache;

    /// <summary>The section now: starts a background search when one is due (never waits for it).</summary>
    public JsonObject Collect()
    {
        cache.StartIfDue();
        return Build(cache.Current());
    }

    public JsonObject Build(UpdateSearchState state)
    {
        var probe = cache.Probe;
        var o = new JsonObject { ["hotfixes"] = Try(hotfixes, "Win32_QuickFixEngineering") };
        AddPending(o, state, probe is null);
        if (probe is null)
        {
            var why = NotMeasured.Because(NotWindows);
            o["reboot_required"] = why.DeepClone();
            o["reboot_detail"] = why.DeepClone();
            o["last_search"] = why.DeepClone();
            o["last_install"] = why;
            return o;
        }
        bool? wua = null, registry = null;
        var detail = new JsonObject
        {
            ["wua"] = Try(() => { wua = probe.RebootRequired(); return JsonValue.Create(wua.Value); }, "Microsoft.Update.SystemInfo.RebootRequired"),
            ["registry"] = Try(() =>
            {
                var (pending, reasons) = probe.PendingRebootKeys();
                registry = pending;
                return new JsonObject { ["pending"] = pending, ["reasons"] = new JsonArray(reasons.Select(r => (JsonNode?)r).ToArray()) };
            }, "pending reboot keys"),
        };
        // One yes is enough; "no" only when both sources were read and both say no.
        o["reboot_required"] = wua == true || registry == true ? true
            : wua == false && registry == false ? false
            : NotMeasured.Because("neither WUA's reboot flag nor the pending-reboot registry keys could be read (see reboot_detail)");
        o["reboot_detail"] = detail;
        try
        {
            var (lastSearch, lastInstall) = probe.LastResults();
            o["last_search"] = Iso(lastSearch);
            o["last_install"] = Iso(lastInstall);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var why = NotMeasured.Because("Microsoft.Update.AutoUpdate.Results: " + UpdateSearchCache.Describe(e));
            o["last_search"] = why.DeepClone();
            o["last_install"] = why;
        }
        return o;
    }

    /// <summary>pending (the list or why not), last_scan_at and pending_summary.</summary>
    private void AddPending(JsonObject o, UpdateSearchState state, bool notWindows)
    {
        string? why = null;
        if (notWindows) why = NotWindows;
        else if (state.Last is null)
            why = state.Running
                ? $"the first Windows Update search is still running (started {Iso(state.StartedAt)}; it can take up to {cache.Options.CapText})"
                : state.Error ?? "no Windows Update search has run yet";
        if (why is not null)
        {
            o["pending"] = NotMeasured.Because(why);
            o["last_scan_at"] = NotMeasured.Because(why);
            return;
        }
        var d = Describe(state.Last!);
        // A later search failed: the last good result stands, and the summary says the refresh did not work.
        if (state.Error is not null) ((JsonObject)d["pending_summary"]!)["refresh_failed"] = state.Error;
        foreach (var key in new[] { "pending", "last_scan_at", "pending_summary" }) o[key] = d[key]!.DeepClone();
    }

    /// <summary>
    /// One search as the section's pending part: pending (the first 50 updates, most severe first), last_scan_at and
    /// pending_summary (counts, severities, total download size, the criteria). WUA's order does not change it.
    /// </summary>
    public static JsonObject Describe(UpdateSearch search)
    {
        var ordered = search.Updates.OrderBy(u => SeverityRank(u.Severity)).ThenBy(u => u.Title, StringComparer.Ordinal).ThenBy(u => u.UpdateId, StringComparer.Ordinal).ToList();
        var bySeverity = new JsonObject();
        foreach (var group in ordered.GroupBy(u => SeverityKey(u.Severity)).OrderBy(g => SeverityRank(g.Key), Comparer<int>.Default))
            bySeverity[group.Key] = group.Count();
        var listed = new JsonArray(ordered.Take(MaxListed).Select(u => (JsonNode?)Item(u)).ToArray());
        return new JsonObject
        {
            ["pending"] = listed,
            ["last_scan_at"] = Iso(search.SearchedAt),
            ["pending_summary"] = new JsonObject
            {
                ["searched_at"] = Iso(search.SearchedAt),
                ["criteria"] = search.Criteria,
                ["count"] = ordered.Count,
                ["downloaded"] = ordered.Count(u => u.IsDownloaded),
                ["by_severity"] = bySeverity,
                ["max_download_bytes"] = ordered.Sum(u => u.MaxDownloadBytes ?? 0),
                ["listed"] = listed.Count,
                ["truncated"] = ordered.Count > MaxListed,
            },
        };
    }

    /// <summary>One pending update in the server's field names (README), plus the agent's extras.</summary>
    public static JsonObject Item(UpdateInfo u) => new()
    {
        ["update_id"] = u.UpdateId,
        ["title"] = u.Title.Length > MaxTitle ? u.Title[..MaxTitle] : u.Title,
        ["kb_ids"] = new JsonArray(u.KbIds.Select(k => (JsonNode?)k).ToArray()),
        ["severity"] = Severity(u.Severity),
        ["categories"] = new JsonArray(u.Categories.Take(10).Select(c => (JsonNode?)c).ToArray()),
        ["is_downloaded"] = u.IsDownloaded,
        ["reboot_required"] = RebootRequired(u.RebootBehavior),
        ["is_hidden"] = u.IsHidden,
        ["last_deployment_change_time"] = Iso(u.LastDeploymentChangeTime),
        ["max_download_bytes"] = u.MaxDownloadBytes,
        ["min_download_bytes"] = u.MinDownloadBytes,
        ["is_mandatory"] = u.IsMandatory,
        ["reboot_behavior"] = u.RebootBehavior,
        ["needs_user_input"] = u.NeedsUserInput,
    };

    /// <summary>WUA's MsrcSeverity as Microsoft writes it (Critical / Important / Moderate / Low); another text as given; none = null.</summary>
    public static string? Severity(string? severity) => SeverityKey(severity) switch
    {
        "unspecified" => null,
        "critical" => "Critical",
        "important" => "Important",
        "moderate" => "Moderate",
        "low" => "Low",
        _ => severity!.Trim(),
    };

    /// <summary>InstallationBehavior.RebootBehavior &gt; 0: always_requires_reboot or can_request_reboot; unknown = null.</summary>
    public static bool? RebootRequired(string? rebootBehavior) => rebootBehavior switch
    {
        "never_reboots" => false,
        "always_requires_reboot" or "can_request_reboot" => true,
        _ => null,
    };

    private static string SeverityKey(string? severity) => severity is { Length: > 0 } s && s.Trim().Length > 0 ? s.Trim().ToLowerInvariant() : "unspecified";

    private static int SeverityRank(string? severity) => SeverityKey(severity) switch
    {
        "critical" => 0, "important" => 1, "moderate" => 2, "low" => 3, "unspecified" => 5, _ => 4,
    };

    public static string? Iso(DateTimeOffset? t) => t?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static JsonNode? Try(Func<JsonNode?> read, string what)
    {
        try { return read(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return NotMeasured.Because($"{what}: {UpdateSearchCache.Describe(e)}");
        }
    }
}

/// <summary>The "updates" inventory collector (any system; on Linux the probe is missing and the section says so).</summary>
public sealed class UpdatesCollector(UpdatesInventory updates, bool waitForSearch = false) : IInventoryCollector
{
    public string Section => "updates";

    public JsonObject? Collect(CancellationToken ct)
    {
        // The `itcc-agent inventory` command waits for the search (capped); the service never does.
        if (waitForSearch && updates.Cache.Current().Last is null)
            return updates.Build(updates.Cache.SearchNowAsync(ct).GetAwaiter().GetResult());
        return updates.Collect();
    }
}
