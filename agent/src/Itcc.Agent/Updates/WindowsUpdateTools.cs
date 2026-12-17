// The wu.* native tools (Phase 2): wu.scan (R0) a fresh Windows Update search, in the inventory section's shape plus ok,
// scanned_at and count; wu.download
// {kb_ids[] | all} (R1, idempotent) and wu.install {kb_ids[] | all, allow_reboot} (R2: the server sets the consent text) one
// update at a time with job progress from 10 to 90 %, per-update results and WUA's codes; wu.hide / wu.unhide {kb_id} (R1).
// Download and install run only here on the PC, as SYSTEM (WUA does not allow them remotely). The agent never restarts the PC:
// wu.install reports reboot_required and leaves the restart to a sys.reboot job. Every WUA call runs on its own thread with a
// cap (a search 10 minutes, everything within the tool's timeout_s); a call still running when the time is up is reported as
// such, never as done. The outputs carry the fields each tool.json's output_schema requires (itcc/tools/wu.*/1/tool.json, verify
// kind output_schema): wu.scan {ok, scanned_at, count, pending[]}, wu.download {ok, downloaded[kb], failed[{kb, result_code}]},
// wu.install {ok, installed[kb], failed[...], reboot_required}, wu.hide / wu.unhide {ok, kb_id, hidden, found}; the per-update
// details and counts come as extra fields.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Itcc.Agent.Tools;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Updates;

public sealed partial class WindowsUpdateTools(IUpdateAgent? agent, UpdatesInventory inventory, ILogger logger)
{
    public const string Scan = "wu.scan";
    public const string Download = "wu.download";
    public const string Install = "wu.install";
    public const string Hide = "wu.hide";
    public const string Unhide = "wu.unhide";
    public const int MaxKbIds = 50;

    public static bool Knows(string name) => name is Scan or Download or Install or Hide or Unhide;

    [GeneratedRegex("^(?:KB)?([0-9]{4,8})$", RegexOptions.IgnoreCase)]
    private static partial Regex KbPattern();

    /// <summary>"KB5044284" from "5044284" or "kb5044284"; null when it is not a KB number.</summary>
    public static string? NormaliseKb(string? text) => text is not null && KbPattern().Match(text.Trim()) is { Success: true } m ? "KB" + m.Groups[1].Value : null;

    /// <param name="progress">Posts job progress (percent, message); best effort.</param>
    /// <param name="ct">The tool's time limit (timeout_s).</param>
    /// <param name="stopping">The agent is stopping (then the run is abandoned, not reported as a timeout).</param>
    public async Task<NativeOutcome> RunAsync(string name, JsonObject parameters, Func<int, string, Task>? progress, CancellationToken ct, CancellationToken stopping)
    {
        progress ??= (_, _) => Task.CompletedTask;
        if (agent is null) return new NativeOutcome(null, "wua_unavailable: Windows Update exists only on Windows");
        try
        {
            return name switch
            {
                Scan => await ScanAsync(parameters, ct),
                Download => await DownloadOrInstallAsync(parameters, install: false, progress, ct, stopping),
                Install => await DownloadOrInstallAsync(parameters, install: true, progress, ct, stopping),
                Hide => await HideAsync(parameters, hide: true, ct),
                Unhide => await HideAsync(parameters, hide: false, ct),
                _ => new NativeOutcome(null, $"unknown_native_tool: this agent has no built-in tool {name}"),
            };
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return new NativeOutcome(null, $"timeout: {name} did not finish within its time limit (a Windows Update call may still be running)");
        }
        catch (WuaException e)
        {
            return new NativeOutcome(null, $"wu_failed: {e.Describe()}");
        }
    }

    // ---- wu.scan ---------------------------------------------------------------------------------------------------------
    private async Task<NativeOutcome> ScanAsync(JsonObject parameters, CancellationToken ct)
    {
        if (Unexpected(parameters, []) is { } bad) return Bad(bad);
        var state = await inventory.Cache.SearchNowAsync(ct);
        var output = inventory.Build(state);
        var fresh = state.Error is null && state.Last is not null;
        var o = new JsonObject { ["ok"] = fresh };
        if (state.Last is not null)
        {
            o["scanned_at"] = UpdatesInventory.Iso(state.Last.SearchedAt);
            o["count"] = state.Last.Updates.Count;
        }
        foreach (var (key, value) in output) o[key] = value?.DeepClone();
        return fresh ? new NativeOutcome(o, null) : new NativeOutcome(o, "wu_search_failed: " + (state.Error ?? "no result"));
    }

    // ---- wu.download / wu.install ----------------------------------------------------------------------------------------
    private sealed record Selection(bool All, IReadOnlyList<string> KbIds, bool AllowReboot);

    private static (Selection? Selection, string? Error) ParseSelection(JsonObject p, bool install)
    {
        if (Unexpected(p, install ? ["kb_ids", "all", "allow_reboot"] : ["kb_ids", "all"]) is { } bad) return (null, bad);
        var all = false;
        if (p["all"] is { } a)
        {
            if (a is not JsonValue av || !av.TryGetValue<bool>(out all)) return (null, "all must be true or false");
        }
        var allowReboot = false;
        if (p["allow_reboot"] is { } r && (r is not JsonValue rv || !rv.TryGetValue<bool>(out allowReboot))) return (null, "allow_reboot must be true or false");
        var kbs = new List<string>();
        if (p["kb_ids"] is { } k)
        {
            if (k is not JsonArray list) return (null, "kb_ids must be a list of KB numbers");
            if (list.Count > MaxKbIds) return (null, $"kb_ids holds at most {MaxKbIds} KB numbers");
            foreach (var item in list)
            {
                var kb = item is JsonValue v && v.TryGetValue<string>(out var s) ? NormaliseKb(s) : null;
                if (kb is null) return (null, $"kb_ids: '{item?.ToJsonString()}' is not a KB number (KB5044284 or 5044284)");
                if (!kbs.Contains(kb)) kbs.Add(kb);
            }
        }
        if (all == (kbs.Count > 0)) return (null, "give either kb_ids (one or more KB numbers) or all: true, not both and not neither");
        return (new Selection(all, kbs, allowReboot), null);
    }

    private async Task<NativeOutcome> DownloadOrInstallAsync(JsonObject parameters, bool install, Func<int, string, Task> progress, CancellationToken ct, CancellationToken stopping)
    {
        var (selection, error) = ParseSelection(parameters, install);
        if (selection is null) return Bad(error!);
        var action = install ? "install" : "download";

        if (install)
        {
            var state = await OnThread(agent!.Installer, ct);
            if (state.IsBusy) return new NativeOutcome(null, $"wu_busy: {WuaErrors.Describe(unchecked((int)0x80240016))} (another Windows Update installation is running; try again later)");
            if (state.RebootRequiredBeforeInstallation) return new NativeOutcome(null, "reboot_required_first: Windows must restart before more updates can install (run sys.reboot, then wu.install again)");
        }

        var searched = await inventory.Cache.SearchNowAsync(ct);
        if (searched.Error is not null || searched.Last is null) return new NativeOutcome(null, "wu_search_failed: " + (searched.Error ?? "no result"));
        var search = searched.Last;
        var (chosen, notPending) = Pick(search, selection);

        var items = new JsonArray();
        var steps = chosen.Sum(u => install && !u.IsDownloaded && !u.NeedsUserInput ? 2 : 1);
        var done = 0;
        int succeeded = 0, failed = 0, skipped = 0;
        var failures = new List<string>();
        var failedList = new JsonArray();
        var rebootRequired = false;
        string? timedOut = null;
        foreach (var update in chosen)
        {
            var item = UpdatesInventory.Item(update);
            var kb = update.KbIds.FirstOrDefault() ?? update.UpdateId;
            if (timedOut is not null)
            {
                item["result"] = "not_started";
                items.Add(item);
                continue;
            }
            try
            {
                if (install && update.NeedsUserInput)
                {
                    item["result"] = "skipped_needs_user_input";
                    item["error"] = "this update asks the user questions while it installs, so it is not installed unattended";
                    skipped++;
                    done++;
                }
                else if (!install && update.IsDownloaded)
                {
                    item["result"] = "already_downloaded";
                    succeeded++;
                    done++;
                }
                else
                {
                    UpdateItemOutcome? downloaded = null;
                    if (!update.IsDownloaded)
                    {
                        downloaded = await OnThread(() => agent!.Download(search, update.UpdateId), ct);
                        done++;
                        await progress(Percent(done, steps), $"downloaded {done} of {steps}: {kb}");
                    }
                    if (!install || (downloaded is not null && !WuaResultCodes.IsSuccess(downloaded.ResultCode)))
                    {
                        Record(item, downloaded!, ref succeeded, ref failed, failures, failedList, update, kb);
                        if (install) item["step"] = "download";
                        items.Add(item);
                        continue;
                    }
                    var installed = await OnThread(() => agent!.Install(search, update.UpdateId), ct);
                    done++;
                    Record(item, installed, ref succeeded, ref failed, failures, failedList, update, kb);
                    item["reboot_required"] = installed.RebootRequired;
                    rebootRequired |= installed.RebootRequired && WuaResultCodes.IsSuccess(installed.ResultCode);
                    items.Add(item);
                    await progress(Percent(done, steps), $"installed {kb} ({WuaResultCodes.Name(installed.ResultCode)})");
                    continue;
                }
            }
            catch (WuaException e)
            {
                item["result"] = "failed";
                item["hresult"] = WuaErrors.Hex(e.Code);
                item["error"] = e.Describe();
                failed++;
                failures.Add($"{kb}: {e.Describe()}");
                failedList.Add(Failure(update, kb, null, e.Code, e.Describe()));
                done++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !stopping.IsCancellationRequested)
            {
                item["result"] = "unknown";
                item["error"] = $"Windows Update was still working on this update when the tool's time ran out; it may finish on its own";
                timedOut = kb;
            }
            items.Add(item);
            await progress(Percent(done, steps), $"{action} {done} of {steps}: {kb}");
        }
        if (chosen.Count > 0) inventory.Cache.MarkStale();

        // The KBs that ended as asked: downloaded (or already were) for wu.download, installed for wu.install.
        var finished = new JsonArray(items.OfType<JsonObject>()
            .Where(i => (string?)i["result"] is "succeeded" or "succeeded_with_errors" or "already_downloaded")
            .Select(i => (JsonNode?)Kb(i)).ToArray());
        var o = new JsonObject
        {
            ["ok"] = failed == 0 && timedOut is null,
            ["action"] = action,
            [install ? "installed" : "downloaded"] = finished,
            ["failed"] = failedList,
            ["selected"] = chosen.Count,
            ["succeeded"] = succeeded,
            ["failed_count"] = failed,
            ["skipped"] = skipped,
            ["not_pending"] = new JsonArray(notPending.Select(k => (JsonNode?)k).ToArray()),
            ["updates"] = items,
        };
        if (chosen.Count == 0)
            o["note"] = selection.All ? "no update is pending" : "none of the requested updates is pending on this PC (already installed, hidden, or not offered to it)";
        if (install)
        {
            bool? wuaReboot = null;
            if (timedOut is null)
            {
                try { wuaReboot = await OnThread(agent!.RebootRequired, ct); }
                catch (WuaException e) { logger.LogWarning("Windows Update reboot flag not read: {Error}", e.Describe()); }
            }
            o["reboot_required"] = rebootRequired || wuaReboot == true;
            o["rebooted"] = false;               // never: a restart is a sys.reboot job the server plans
            o["allow_reboot"] = selection.AllowReboot;
        }
        logger.LogInformation("wu.{Action}: {Selected} selected, {Ok} ok, {Failed} failed", action, chosen.Count, succeeded, failed);

        if (timedOut is not null) return new NativeOutcome(o, $"timeout: the tool's time ran out while Windows Update worked on {timedOut}");
        if (failed == 0 && succeeded == 0 && skipped > 0)
        {
            o["ok"] = false;
            return new NativeOutcome(o, $"wu_nothing_installed: every selected update needs a signed-in user to answer its questions ({skipped})");
        }
        if (failed == 0) return new NativeOutcome(o, null);
        var summary = string.Join("; ", failures.Take(3)) + (failures.Count > 3 ? $"; and {failures.Count - 3} more" : "");
        return new NativeOutcome(o, succeeded == 0
            ? $"wu_failed: no {action} succeeded: {summary}"
            : $"wu_some_failed: {failed} of {failed + succeeded} {action}s failed: {summary}");
    }

    private static void Record(JsonObject item, UpdateItemOutcome outcome, ref int succeeded, ref int failed, List<string> failures, JsonArray failedList,
        UpdateInfo update, string kb)
    {
        item["result"] = WuaResultCodes.Name(outcome.ResultCode);
        if (outcome.HResult != 0)
        {
            item["hresult"] = WuaErrors.Hex(outcome.HResult);
            item["error"] = WuaErrors.Describe(outcome.HResult);
        }
        if (WuaResultCodes.IsSuccess(outcome.ResultCode)) succeeded++;
        else
        {
            failed++;
            failures.Add($"{kb}: {WuaResultCodes.Name(outcome.ResultCode)}" + (outcome.HResult != 0 ? $" {WuaErrors.Describe(outcome.HResult)}" : ""));
            failedList.Add(Failure(update, kb, outcome.ResultCode, outcome.HResult, outcome.HResult != 0 ? WuaErrors.Describe(outcome.HResult) : null));
        }
    }

    /// <summary>One entry of the failed list: {kb, kb_ids, update_id, result_code (WUA's OperationResultCode; null when WUA threw), result, hresult, error}.</summary>
    private static JsonObject Failure(UpdateInfo update, string kb, int? resultCode, int hresult, string? error) => new()
    {
        ["kb"] = kb,
        ["kb_ids"] = new JsonArray(update.KbIds.Select(k => (JsonNode?)k).ToArray()),
        ["update_id"] = update.UpdateId,
        ["result_code"] = resultCode,
        ["result"] = resultCode is { } c ? WuaResultCodes.Name(c) : "failed",
        ["hresult"] = hresult != 0 ? WuaErrors.Hex(hresult) : null,
        ["error"] = error,
    };

    /// <summary>An update's first KB id (its update id when it has none), from its item.</summary>
    private static string Kb(JsonObject item) =>
        item["kb_ids"] is JsonArray { Count: > 0 } k && (string?)k[0] is { } first ? first : (string?)item["update_id"] ?? "";

    private static (List<UpdateInfo> Chosen, List<string> NotPending) Pick(UpdateSearch search, Selection selection)
    {
        if (selection.All) return (search.Updates.ToList(), []);
        var chosen = new List<UpdateInfo>();
        var missing = new List<string>();
        foreach (var kb in selection.KbIds)
        {
            var matches = search.Updates.Where(u => u.KbIds.Any(k => NormaliseKb(k) == kb)).ToList();
            if (matches.Count == 0) missing.Add(kb);
            foreach (var m in matches) if (!chosen.Contains(m)) chosen.Add(m);
        }
        return (chosen, missing);
    }

    private static int Percent(int done, int steps) => steps <= 0 ? 90 : 10 + (int)(80L * Math.Min(done, steps) / steps);

    // ---- wu.hide / wu.unhide ---------------------------------------------------------------------------------------------
    private async Task<NativeOutcome> HideAsync(JsonObject parameters, bool hide, CancellationToken ct)
    {
        if (Unexpected(parameters, ["kb_id"]) is { } bad) return Bad(bad);
        var kb = parameters["kb_id"] is JsonValue v && v.TryGetValue<string>(out var s) ? NormaliseKb(s) : null;
        if (kb is null) return Bad("kb_id must be a KB number (KB5044284 or 5044284)");
        // Hide looks among the visible updates, unhide among the hidden ones; the other list tells "already so" from "unknown".
        var from = await SearchCapped(hidden: !hide, ct);
        var matches = from.Updates.Where(u => u.KbIds.Any(k => NormaliseKb(k) == kb)).ToList();
        var o = new JsonObject { ["ok"] = true, ["kb_id"] = kb };
        if (matches.Count == 0)
        {
            var other = await SearchCapped(hidden: hide, ct);
            var already = other.Updates.Where(u => u.KbIds.Any(k => NormaliseKb(k) == kb)).ToList();
            if (already.Count == 0)
                return new NativeOutcome(new JsonObject { ["ok"] = false, ["kb_id"] = kb, ["found"] = false },
                    $"not_found: {kb} is not a pending update on this PC (installed already, or not offered to it)");
            o["hidden"] = hide;
            o["found"] = true;
            o["result"] = hide ? "already_hidden" : "already_visible";
            o["updates"] = new JsonArray(already.Select(u => (JsonNode?)new JsonObject { ["update_id"] = u.UpdateId, ["title"] = u.Title }).ToArray());
            return new NativeOutcome(o, null);
        }
        var done = new JsonArray();
        foreach (var u in matches)
        {
            try
            {
                await OnThread(() => { agent!.SetHidden(from, u.UpdateId, hide); return true; }, ct);
            }
            catch (WuaException e)
            {
                return new NativeOutcome(null, $"wu_failed: {(hide ? "hiding" : "unhiding")} {kb} ({u.Title}) failed: {e.Describe()}");
            }
            done.Add(new JsonObject { ["update_id"] = u.UpdateId, ["title"] = u.Title });
        }
        inventory.Cache.MarkStale();
        o["hidden"] = hide;
        o["found"] = true;
        o["result"] = hide ? "hidden" : "unhidden";
        o["updates"] = done;
        return new NativeOutcome(o, null);
    }

    /// <summary>A search of its own (hidden or visible), capped like the inventory's.</summary>
    private async Task<UpdateSearch> SearchCapped(bool hidden, CancellationToken ct)
    {
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cap.CancelAfter(inventory.Cache.Options.Cap);
        try
        {
            return await OnThread(() => agent!.Search(hidden), cap.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WuaException(unchecked((int)0x8024000B), $"the Windows Update search took longer than {inventory.Cache.Options.CapText}");
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    /// <summary>Runs a blocking WUA call on its own thread; the wait ends with <paramref name="ct"/>, the call may go on.</summary>
    private static Task<T> OnThread<T>(Func<T> call, CancellationToken ct) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(ct);

    private static string? Unexpected(JsonObject p, string[] allowed)
    {
        var extra = p.Select(kv => kv.Key).Where(k => !allowed.Contains(k)).ToList();
        return extra.Count == 0 ? null : $"unknown parameter {string.Join(", ", extra)}";
    }

    private static NativeOutcome Bad(string detail) => new(null, "bad_params: " + detail);
}
