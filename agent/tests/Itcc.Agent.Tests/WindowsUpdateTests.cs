// Windows Update (Phase 2) without Windows: the inventory's updates section from a background search (capped, failures
// reported with WUA's code and text, at most 50 listed), and the wu.* native tools end to end through the tool runner with
// FakeUpdateAgent: scan, download (idempotent, progress 10..90), install (per-update results, reboot flag, never a restart,
// busy / reboot-first refusals, updates that need a user), hide / unhide, parameter checks and the time limit.
using System.Text.Json.Nodes;
using Itcc.Agent.Updates;
using Itcc.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Tests;

public class WindowsUpdateTests
{
    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 10, 10, 8, 0, 0, TimeSpan.Zero);
    }

    private static FakeUpdateAgent Agent()
    {
        var a = new FakeUpdateAgent { Now = () => new DateTimeOffset(2026, 10, 10, 8, 0, 0, TimeSpan.Zero) };
        a.Pending.Add(FakeUpdateAgent.Update("KB5044284", "2026-10 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5044284)", "Critical", 800_000_000));
        a.Pending.Add(FakeUpdateAgent.Update("KB5043937", "2026-10 .NET Framework update (KB5043937)", "Important", 70_000_000, downloaded: true));
        a.Pending.Add(FakeUpdateAgent.Update("KB890830", "Windows Malicious Software Removal Tool x64 - v5.131 (KB890830)", null, 80_000_000, reboot: "never_reboots"));
        a.LastSearch = new DateTimeOffset(2026, 10, 9, 22, 15, 0, TimeSpan.Zero);
        a.LastInstall = new DateTimeOffset(2026, 10, 2, 3, 0, 0, TimeSpan.Zero);
        a.RegistryReboot = (true, ["windows_update"]);
        return a;
    }

    private static UpdatesInventory Inventory(IUpdateProbe? probe, UpdateSearchOptions? options = null, IClock? clock = null) =>
        new(new UpdateSearchCache(probe, clock ?? new TestClock(), NullLogger.Instance, options), () => new JsonArray(new JsonObject { ["hot_fix_id"] = "KB5040000" }));

    private static async Task Settled(UpdateSearchCache cache)
    {
        for (var i = 0; i < 500 && cache.Current().Running; i++) await Task.Delay(10);
        Assert.False(cache.Current().Running);
    }

    [Fact]
    public async Task Updates_section_shows_the_background_search_once_it_has_run()
    {
        var agent = Agent();
        using var gate = new ManualResetEventSlim();
        agent.OnSearch = () => gate.Wait(TimeSpan.FromSeconds(10));
        var inventory = Inventory(agent);

        var first = inventory.Collect();                                      // never waits for WUA
        Assert.True((bool)first["pending"]!["not_measured"]!);
        Assert.Contains("still running", (string)first["pending"]!["reason"]!);
        gate.Set();
        await Settled(inventory.Cache);

        var data = inventory.Collect();
        var summary = data["pending_summary"]!.AsObject();
        Assert.Equal(3, (int)summary["count"]!);
        Assert.Equal(1, (int)summary["downloaded"]!);
        Assert.Equal(950_000_000, (long)summary["max_download_bytes"]!);
        Assert.Equal("""{"critical":1,"important":1,"unspecified":1}""", summary["by_severity"]!.ToJsonString());
        var pending = data["pending"]!.AsArray();                             // the server's contract: a list
        Assert.Equal(3, pending.Count);
        Assert.Equal("KB5044284", (string)pending[0]!["kb_ids"]![0]!);       // most severe first
        Assert.Equal("Critical", (string)pending[0]!["severity"]!);
        Assert.Null(pending[2]!["severity"]);
        Assert.False((bool)summary["truncated"]!);
        Assert.Equal("2026-10-10T08:00:00Z", (string)summary["searched_at"]!);
        Assert.Equal("2026-10-10T08:00:00Z", (string)data["last_scan_at"]!);
        Assert.Equal("IsInstalled=0 and IsHidden=0 and Type='Software'", (string)summary["criteria"]!);
        Assert.True((bool)data["reboot_required"]!);                           // the registry says so, WUA does not
        Assert.False((bool)data["reboot_detail"]!["wua"]!);
        Assert.True((bool)data["reboot_detail"]!["registry"]!["pending"]!);
        Assert.Equal("2026-10-09T22:15:00Z", (string)data["last_search"]!);
        Assert.Equal("2026-10-02T03:00:00Z", (string)data["last_install"]!);
        Assert.Equal("KB5040000", (string)data["hotfixes"]![0]!["hot_fix_id"]!);

        // Within six hours no new search; after a change (MarkStale) the next collection searches again.
        inventory.Collect();
        Assert.Equal(1, agent.Searches);
        inventory.Cache.MarkStale();
        inventory.Collect();
        await Settled(inventory.Cache);
        Assert.Equal(2, agent.Searches);
    }

    [Fact]
    public void Section_hash_is_stable_for_the_same_search_and_lists_at_most_50_most_severe_first()
    {
        var updates = Enumerable.Range(0, 60).Select(i => FakeUpdateAgent.Update($"KB{5000000 + i}", $"Update {i:00}", i == 59 ? "Critical" : "Low")).ToList();
        var search = new UpdateSearch(updates, "c", DateTimeOffset.UnixEpoch);
        var a = UpdatesInventory.Describe(search);
        var b = UpdatesInventory.Describe(search with { Updates = updates.AsEnumerable().Reverse().ToList() });
        Assert.Equal(Sha256.OfCanonical(a), Sha256.OfCanonical(b));            // WUA's order does not change the hash
        Assert.Equal(60, (int)a["pending_summary"]!["count"]!);
        Assert.Equal(50, (int)a["pending_summary"]!["listed"]!);
        Assert.True((bool)a["pending_summary"]!["truncated"]!);
        Assert.Equal(50, a["pending"]!.AsArray().Count);
        Assert.Equal("Update 59", (string)a["pending"]![0]!["title"]!);
    }

    [Fact]
    public async Task A_failed_search_is_not_measured_with_the_WUA_code_and_readable_text()
    {
        var agent = Agent();
        agent.SearchError = new WuaException(unchecked((int)0x8024402C), "WinHttp error");
        var inventory = Inventory(agent);
        var state = await inventory.Cache.SearchNowAsync(CancellationToken.None);
        Assert.Null(state.Last);
        var reason = (string)inventory.Build(state)["pending"]!["reason"]!;
        Assert.Contains("0x8024402C WU_E_PT_WINHTTP_NAME_NOT_RESOLVED", reason);
        Assert.Contains("could not be resolved", reason);

        // A later failure keeps the last good result and says the refresh failed.
        agent.SearchError = null;
        await inventory.Cache.SearchNowAsync(CancellationToken.None);
        agent.SearchError = new UnauthorizedAccessException("Access is denied.");
        var after = await inventory.Cache.SearchNowAsync(CancellationToken.None);
        var section = inventory.Build(after);
        Assert.Equal(3, section["pending"]!.AsArray().Count);
        Assert.Equal(3, (int)section["pending_summary"]!["count"]!);
        Assert.Contains("0x80070005 E_ACCESSDENIED", (string)section["pending_summary"]!["refresh_failed"]!);
    }

    [Fact]
    public async Task A_search_over_the_cap_is_reported_and_none_starts_while_it_still_runs()
    {
        var agent = Agent();
        using var gate = new ManualResetEventSlim();
        agent.OnSearch = () => gate.Wait(TimeSpan.FromSeconds(10));
        var inventory = Inventory(agent, new UpdateSearchOptions { Cap = TimeSpan.FromMilliseconds(200), RetryAfterFailure = TimeSpan.Zero });
        var state = await inventory.Cache.SearchNowAsync(CancellationToken.None);
        Assert.Contains("took longer than 0.2 s", state.Error);
        inventory.Collect();
        var again = await inventory.Cache.SearchNowAsync(CancellationToken.None);
        Assert.Contains("still running", again.Error);
        Assert.Equal(1, agent.Searches);
        gate.Set();
    }

    [Fact]
    public void Common_WUA_codes_read_as_text()
    {
        Assert.Equal("0x80240022 WU_E_ALL_UPDATES_FAILED: the operation failed for every update", WuaErrors.Describe(unchecked((int)0x80240022)));
        Assert.StartsWith("0x8024402C WU_E_PT_WINHTTP_NAME_NOT_RESOLVED: ", WuaErrors.Describe(unchecked((int)0x8024402C)));
        Assert.StartsWith("0x80070005 E_ACCESSDENIED: access denied", WuaErrors.Describe(unchecked((int)0x80070005)));
        Assert.Equal("0x80241234: something odd", WuaErrors.Describe(unchecked((int)0x80241234), "something odd"));
        Assert.Equal("succeeded_with_errors", WuaResultCodes.Name(3));
        Assert.Equal("KB5044284", WindowsUpdateTools.NormaliseKb("5044284"));
        Assert.Equal("KB5044284", WindowsUpdateTools.NormaliseKb(" kb5044284 "));
        Assert.Null(WindowsUpdateTools.NormaliseKb("KB12"));
        Assert.Null(WindowsUpdateTools.NormaliseKb("5044284; rm"));
    }

    // ---- the tools through the runner ------------------------------------------------------------------------------------

    private static async Task<ToolRig> RigAsync(FakeUpdateAgent? agent)
    {
        var t = await ToolRig.CreateAsync(updates: agent);
        foreach (var name in new[] { WindowsUpdateTools.Scan, WindowsUpdateTools.Download, WindowsUpdateTools.Install, WindowsUpdateTools.Hide, WindowsUpdateTools.Unhide })
            t.AddTool(name, kind: "native", paramsSchema: Schema(name), timeoutS: 3600);
        return t;
    }

    /// <summary>The params_schema each wu.* tool.json carries (README "Windows Update").</summary>
    private static JsonObject Schema(string name)
    {
        const string kbs = """{"type":"array","items":{"type":"string","pattern":"^(KB|kb)?[0-9]{4,8}$","maxLength":10},"minItems":1,"maxItems":50}""";
        var json = name switch
        {
            WindowsUpdateTools.Download => """{"type":"object","properties":{"kb_ids":""" + kbs + ""","all":{"type":"boolean"}},"additionalProperties":false}""",
            WindowsUpdateTools.Install => """{"type":"object","properties":{"kb_ids":""" + kbs + ""","all":{"type":"boolean"},"allow_reboot":{"type":"boolean"}},"additionalProperties":false}""",
            WindowsUpdateTools.Hide or WindowsUpdateTools.Unhide => """{"type":"object","properties":{"kb_id":{"type":"string","pattern":"^(KB|kb)?[0-9]{4,8}$","maxLength":10}},"required":["kb_id"],"additionalProperties":false}""",
            _ => """{"type":"object","properties":{},"additionalProperties":false}""",
        };
        return JsonNode.Parse(json)!.AsObject();
    }

    private static async Task<JsonObject> Run(ToolRig t, long id, string name, JsonObject? p = null)
    {
        var (result, _) = await t.RunAsync(t.Job(id, name, kind: "native", parameters: p, timeoutS: 3600));
        return result!;
    }

    private static List<int> Percents(ToolRig t, long id) =>
        t.Server.Progress.Where(p => p.JobId == id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Select(p => (int)p.Body["percent"]!).ToList();

    [Fact]
    public async Task Scan_returns_a_fresh_search_in_the_inventory_shape()
    {
        var agent = Agent();
        using var t = await RigAsync(agent);
        var result = await Run(t, 60, WindowsUpdateTools.Scan);
        Assert.Equal("succeeded", (string)result["status"]!);
        var output = result["output"]!;
        Assert.True((bool)output["ok"]!);
        Assert.Equal(3, (int)output["count"]!);
        Assert.Equal(3, output["pending"]!.AsArray().Count);
        Assert.Equal("2026-10-10T08:00:00Z", (string)output["scanned_at"]!);
        Assert.NotNull(output["hotfixes"]);
        Assert.True((bool)output["reboot_required"]!);
        Assert.True((bool)output["reboot_detail"]!["registry"]!["pending"]!);

        agent.SearchError = new WuaException(unchecked((int)0x80070422), "disabled");
        var failed = await Run(t, 61, WindowsUpdateTools.Scan);
        Assert.Equal("failed", (string)failed["status"]!);
        Assert.StartsWith("wu_search_failed: Windows Update search failed: 0x80070422 ERROR_SERVICE_DISABLED", (string)failed["error"]!);
        Assert.False((bool)failed["output"]!["ok"]!);
    }

    [Fact]
    public async Task Download_all_fetches_what_is_missing_posts_progress_and_is_idempotent()
    {
        var agent = Agent();
        using var t = await RigAsync(agent);
        var result = await Run(t, 62, WindowsUpdateTools.Download, new JsonObject { ["all"] = true });
        Assert.Equal("succeeded", (string)result["status"]!);
        var output = result["output"]!;
        Assert.Equal(3, (int)output["selected"]!);
        Assert.Equal(3, (int)output["succeeded"]!);
        var results = output["updates"]!.AsArray().ToDictionary(u => (string)u!["kb_ids"]![0]!, u => (string)u!["result"]!);
        Assert.Equal("succeeded", results["KB5044284"]);
        Assert.Equal("already_downloaded", results["KB5043937"]);
        Assert.Equal(["download id-KB5044284", "download id-KB890830"], agent.Calls.Where(c => c.StartsWith("download", StringComparison.Ordinal)));
        Assert.Equal("""["KB5044284","KB5043937","KB890830"]""", output["downloaded"]!.ToJsonString());   // wu.download's output_schema
        Assert.Empty(output["failed"]!.AsArray());
        Assert.Equal(0, (int)output["failed_count"]!);
        var percents = Percents(t, 62);
        Assert.Equal(10, percents[0]);                                       // "starting"
        Assert.Equal(90, percents[^1]);
        Assert.True(percents.Zip(percents.Skip(1)).All(p => p.First <= p.Second), string.Join(",", percents));
        Assert.All(percents, p => Assert.InRange(p, 10, 90));

        // Again: everything is downloaded, nothing is fetched.
        var again = await Run(t, 63, WindowsUpdateTools.Download, new JsonObject { ["all"] = true });
        Assert.Equal("succeeded", (string)again["status"]!);
        Assert.Equal(2, agent.Calls.Count(c => c.StartsWith("download", StringComparison.Ordinal)));

        // A KB that is not pending is named, not invented.
        var unknown = await Run(t, 64, WindowsUpdateTools.Download, new JsonObject { ["kb_ids"] = new JsonArray("KB1234567") });
        Assert.Equal("succeeded", (string)unknown["status"]!);
        Assert.Equal("KB1234567", (string)unknown["output"]!["not_pending"]![0]!);
        Assert.Contains("none of the requested updates is pending", (string)unknown["output"]!["note"]!);
    }

    [Fact]
    public async Task Install_reports_each_update_the_reboot_flag_and_never_restarts()
    {
        var agent = Agent();
        agent.InstallOutcomes["id-KB5044284"] = new UpdateItemOutcome(WuaResultCodes.Succeeded, 0, RebootRequired: true);
        agent.InstallOutcomes["id-KB5043937"] = new UpdateItemOutcome(WuaResultCodes.Failed, unchecked((int)0x80240022));
        using var t = await RigAsync(agent);
        var result = await Run(t, 65, WindowsUpdateTools.Install, new JsonObject { ["kb_ids"] = new JsonArray("KB5044284", "5043937"), ["allow_reboot"] = false });

        Assert.Equal("failed", (string)result["status"]!);
        Assert.StartsWith("wu_some_failed: 1 of 2 installs failed: KB5043937: failed 0x80240022 WU_E_ALL_UPDATES_FAILED", (string)result["error"]!);
        var output = result["output"]!;
        Assert.False((bool)output["ok"]!);
        Assert.True((bool)output["reboot_required"]!);
        Assert.False((bool)output["rebooted"]!);
        var byKb = output["updates"]!.AsArray().ToDictionary(u => (string)u!["kb_ids"]![0]!);
        Assert.Equal("succeeded", (string)byKb["KB5044284"]!["result"]!);
        Assert.True((bool)byKb["KB5044284"]!["reboot_required"]!);
        Assert.Equal("failed", (string)byKb["KB5043937"]!["result"]!);
        Assert.Equal("0x80240022", (string)byKb["KB5043937"]!["hresult"]!);
        Assert.Equal("""["KB5044284"]""", output["installed"]!.ToJsonString());                     // wu.install's output_schema
        var failedOne = Assert.Single(output["failed"]!.AsArray())!;
        Assert.Equal("KB5043937", (string)failedOne["kb"]!);
        Assert.Equal(WuaResultCodes.Failed, (int)failedOne["result_code"]!);
        Assert.Equal("0x80240022", (string)failedOne["hresult"]!);
        Assert.Equal(1, (int)output["failed_count"]!);
        // KB5044284 was not downloaded: downloaded first, then installed; the .NET one was already downloaded.
        Assert.Equal(["download id-KB5044284", "install id-KB5044284", "install id-KB5043937"], agent.Calls.Where(c => !c.StartsWith("search", StringComparison.Ordinal)));
        Assert.Equal(90, Percents(t, 65)[^1]);
    }

    [Fact]
    public async Task Install_maps_an_access_denied_error_and_skips_updates_that_need_a_user()
    {
        var agent = Agent();
        agent.Pending.Add(FakeUpdateAgent.Update("KB5050000", "Driver-like update that asks questions", "Moderate", needsUserInput: true));
        agent.InstallErrors["id-KB5044284"] = new WuaException(unchecked((int)0x80070005), "Access is denied.");
        using var t = await RigAsync(agent);
        var result = await Run(t, 66, WindowsUpdateTools.Install, new JsonObject { ["kb_ids"] = new JsonArray("KB5044284", "KB5050000") });
        Assert.Equal("failed", (string)result["status"]!);
        Assert.StartsWith("wu_failed: no install succeeded: KB5044284: 0x80070005 E_ACCESSDENIED", (string)result["error"]!);
        var byKb = result["output"]!["updates"]!.AsArray().ToDictionary(u => (string)u!["kb_ids"]![0]!);
        Assert.Equal("skipped_needs_user_input", (string)byKb["KB5050000"]!["result"]!);
        Assert.DoesNotContain("install id-KB5050000", agent.Calls);
    }

    [Fact]
    public async Task Install_is_refused_while_another_runs_or_a_restart_is_owed()
    {
        var agent = Agent();
        using var t = await RigAsync(agent);
        agent.InstallerNow = new InstallerState(IsBusy: true, RebootRequiredBeforeInstallation: false);
        var busy = await Run(t, 67, WindowsUpdateTools.Install, new JsonObject { ["all"] = true });
        Assert.StartsWith("wu_busy: 0x80240016 WU_E_INSTALL_NOT_ALLOWED", (string)busy["error"]!);
        agent.InstallerNow = new InstallerState(IsBusy: false, RebootRequiredBeforeInstallation: true);
        var reboot = await Run(t, 68, WindowsUpdateTools.Install, new JsonObject { ["all"] = true });
        Assert.StartsWith("reboot_required_first:", (string)reboot["error"]!);
        Assert.DoesNotContain(agent.Calls, c => c.StartsWith("install", StringComparison.Ordinal) || c.StartsWith("download", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hide_and_unhide_are_idempotent_and_an_unknown_KB_is_not_found()
    {
        var agent = Agent();
        using var t = await RigAsync(agent);
        var hidden = await Run(t, 69, WindowsUpdateTools.Hide, new JsonObject { ["kb_id"] = "KB890830" });
        Assert.Equal("succeeded", (string)hidden["status"]!);
        Assert.Equal("hidden", (string)hidden["output"]!["result"]!);
        Assert.True((bool)hidden["output"]!["hidden"]!);                     // wu.hide's output_schema: kb_id, hidden (found)
        Assert.True((bool)hidden["output"]!["found"]!);
        Assert.Equal("KB890830", (string)hidden["output"]!["kb_id"]!);
        Assert.True(agent.Pending.Single(u => u.UpdateId == "id-KB890830").IsHidden);
        var again = await Run(t, 70, WindowsUpdateTools.Hide, new JsonObject { ["kb_id"] = "890830" });
        Assert.Equal("already_hidden", (string)again["output"]!["result"]!);
        var shown = await Run(t, 71, WindowsUpdateTools.Unhide, new JsonObject { ["kb_id"] = "KB890830" });
        Assert.Equal("unhidden", (string)shown["output"]!["result"]!);
        Assert.False((bool)shown["output"]!["hidden"]!);
        Assert.False(agent.Pending.Single(u => u.UpdateId == "id-KB890830").IsHidden);
        var unknown = await Run(t, 72, WindowsUpdateTools.Hide, new JsonObject { ["kb_id"] = "KB1111111" });
        Assert.StartsWith("not_found: KB1111111", (string)unknown["error"]!);
        Assert.False((bool)unknown["output"]!["found"]!);
    }

    [Fact]
    public async Task Bad_selections_are_refused_and_an_agent_without_WUA_says_so()
    {
        using var t = await RigAsync(Agent());
        var both = await Run(t, 73, WindowsUpdateTools.Download, new JsonObject { ["all"] = true, ["kb_ids"] = new JsonArray("KB5044284") });
        Assert.StartsWith("bad_params: give either kb_ids", (string)both["error"]!);
        var neither = await Run(t, 74, WindowsUpdateTools.Install, new JsonObject { ["all"] = false });
        Assert.StartsWith("bad_params: give either kb_ids", (string)neither["error"]!);

        using var none = await RigAsync(null);                             // no Windows Update Agent, on Windows too (the rig never takes the host's)
        var scan = await Run(none, 75, WindowsUpdateTools.Scan);
        Assert.Equal("wua_unavailable: Windows Update exists only on Windows", (string)scan["error"]!);
    }

    [Fact]
    public async Task An_install_still_running_when_the_time_is_up_is_reported_as_unknown_not_done()
    {
        var agent = Agent();
        using var gate = new ManualResetEventSlim();
        agent.InstallErrors.Clear();
        var inventory = Inventory(agent);
        var slow = new SlowInstallAgent(agent, gate);
        var tools = new WindowsUpdateTools(slow, new UpdatesInventory(new UpdateSearchCache(slow, new TestClock(), NullLogger.Instance), () => null), NullLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var outcome = await tools.RunAsync(WindowsUpdateTools.Install, new JsonObject { ["kb_ids"] = new JsonArray("KB5043937", "KB890830") }, null, limit.Token, CancellationToken.None);
        gate.Set();
        Assert.StartsWith("timeout: the tool's time ran out while Windows Update worked on KB5043937", outcome.Error);
        var items = outcome.Output!["updates"]!.AsArray();
        Assert.Equal("unknown", (string)items[0]!["result"]!);
        Assert.Equal("not_started", (string)items[1]!["result"]!);
        Assert.False((bool)outcome.Output["ok"]!);
    }

    // ---- the server's contract (tools/README.md "What the agent sends for Windows Update", tools/wu.*/1/tool.json) --

    /// <summary>
    /// The server's documented sample of one pending update: the README's field list, as the server's own test builds it
    /// (itcc/server/test/patching.test.js upd('KB5031234', {published})): every field, with this name and this value, must be in
    /// the agent's item (the agent may add more).
    /// </summary>
    private const string ServerSample = """
        {"update_id":"id-KB5031234","title":"2026-10 Update (KB5031234)","kb_ids":["KB5031234"],"severity":"Important",
         "categories":["Security Updates"],"is_downloaded":false,"reboot_required":true,"is_hidden":false,
         "last_deployment_change_time":"2026-09-12T17:00:00Z"}
        """;

    [Fact]
    public async Task Updates_section_has_the_servers_field_names_and_values()
    {
        var agent = new FakeUpdateAgent { Now = () => new DateTimeOffset(2026, 10, 10, 6, 0, 0, TimeSpan.Zero) };
        agent.Pending.Add(FakeUpdateAgent.Update("KB5031234", "2026-10 Update (KB5031234)", "Important", published: new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero)));
        agent.Pending.Add(FakeUpdateAgent.Update("KB890830", "Malicious Software Removal Tool", null, reboot: "never_reboots", downloaded: true));
        var inventory = Inventory(agent);
        var data = inventory.Build(await inventory.Cache.SearchNowAsync(CancellationToken.None));

        // As modules/patching/updates.js pendingOf reads it: data.pending is an array, data.last_scan_at an ISO time,
        // data.reboot_required a boolean.
        var pending = Assert.IsType<JsonArray>(data["pending"]);
        Assert.Equal("2026-10-10T06:00:00Z", (string)data["last_scan_at"]!);
        Assert.True(data["reboot_required"] is JsonValue r && r.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False);

        var item = pending.Single(u => (string)u!["update_id"]! == "id-KB5031234")!.AsObject();
        foreach (var (key, expected) in JsonNode.Parse(ServerSample)!.AsObject())
        {
            Assert.True(item.ContainsKey(key), $"the agent's item has no {key}: {item.ToJsonString()}");
            Assert.True(JsonNode.DeepEquals(expected, item[key]), $"{key}: the server's sample says {expected?.ToJsonString()}, the agent sends {item[key]?.ToJsonString()}");
        }
        Assert.Equal(25_000_000, (long)item["min_download_bytes"]!);         // the agent's extras stay
        Assert.Equal("can_request_reboot", (string)item["reboot_behavior"]!);

        var msrt = pending.Single(u => (string)u!["update_id"]! == "id-KB890830")!;
        Assert.Null(msrt["severity"]);                                       // no MSRC severity: null, never invented
        Assert.False((bool)msrt["reboot_required"]!);                        // RebootBehavior 0
        Assert.True((bool)msrt["is_downloaded"]!);
        Assert.Null(msrt["last_deployment_change_time"]);

        // Not measured stays {not_measured, reason} (the server then never counts the PC as compliant).
        var none = Inventory(null).Collect();
        Assert.True((bool)none["pending"]!["not_measured"]!);
        Assert.Equal("Windows Update exists only on Windows", (string)none["pending"]!["reason"]!);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("critical", "Critical")]
    [InlineData(" Important ", "Important")]
    [InlineData("MODERATE", "Moderate")]
    [InlineData("Low", "Low")]
    [InlineData("Unknown Rating", "Unknown Rating")]
    [InlineData("  ", null)]
    public void Severity_is_written_as_Microsoft_writes_it(string? wua, string? expected) => Assert.Equal(expected, UpdatesInventory.Severity(wua));

    [Fact]
    public async Task Every_wu_tool_ends_verified_against_its_real_tool_json()
    {
        var agent = Agent();
        agent.InstallOutcomes["id-KB5044284"] = new UpdateItemOutcome(WuaResultCodes.Succeeded, 0, RebootRequired: true);
        using var t = await ToolRig.CreateAsync(updates: agent);
        var timeouts = new Dictionary<string, int>();
        foreach (var name in new[] { WindowsUpdateTools.Scan, WindowsUpdateTools.Download, WindowsUpdateTools.Install, WindowsUpdateTools.Hide, WindowsUpdateTools.Unhide })
        {
            var tool = RepoTools.ToolJson(name, "1");
            Assert.Equal("native", (string)tool["kind"]!);
            Assert.Equal("output_schema", (string)tool["verify"]!["kind"]!);
            timeouts[name] = (int)tool["timeout_s"]!;
            t.AddTool(name, kind: "native", runAs: (string)tool["run_as"]!, paramsSchema: tool["params_schema"]!.AsObject(), verify: tool["verify"],
                outputSchema: tool["output_schema"]!.AsObject(), timeoutS: timeouts[name]);
        }
        async Task<JsonObject> Verified(long id, string name, JsonObject p)
        {
            var (result, _) = await t.RunAsync(t.Job(id, name, kind: "native", parameters: p, timeoutS: timeouts[name]));
            Assert.True((string?)result!["status"] == "succeeded", result.ToJsonString());
            Assert.True((bool)result["verify"]!["ok"]!, result.ToJsonString());
            Assert.Contains("matches output_schema", (string)result["verify"]!["detail"]!);
            return result["output"]!.AsObject();
        }
        Assert.Equal(3, (await Verified(80, WindowsUpdateTools.Scan, []))["pending"]!.AsArray().Count);
        Assert.Equal("""["KB5044284"]""", (await Verified(81, WindowsUpdateTools.Download, new JsonObject { ["kb_ids"] = new JsonArray("KB5044284") }))["downloaded"]!.ToJsonString());
        var installed = await Verified(82, WindowsUpdateTools.Install, new JsonObject { ["kb_ids"] = new JsonArray("KB5044284"), ["allow_reboot"] = false });
        Assert.True((bool)installed["reboot_required"]!);
        Assert.True((bool)(await Verified(83, WindowsUpdateTools.Hide, new JsonObject { ["kb_id"] = "KB890830" }))["hidden"]!);
        Assert.False((bool)(await Verified(84, WindowsUpdateTools.Unhide, new JsonObject { ["kb_id"] = "KB890830" }))["hidden"]!);
    }

    /// <summary>
    /// The keep-alive on a manual clock (CI run 38055546468 used real 100 ms steps: on a busy Windows runner it never woke during
    /// the install, then posted "starting" after the install's 90 %). Two updates: the first installs at once, the second is downloaded (both post progress) and its
    /// install waits. Each 4-minute step repeats the NEWEST progress (the download's, not "starting" or the first install's);
    /// after the run nothing more is posted and the result comes last.
    /// </summary>
    [Fact]
    public async Task A_long_install_posts_its_last_progress_again_until_it_ends()
    {
        var agent = Agent();
        using var gate = new ManualResetEventSlim();
        var slow = new SlowInstallAgent(agent, gate, waitFrom: 2);
        var time = new ManualTime();
        var every = TimeSpan.FromMinutes(4);
        using var t = await ToolRig.CreateAsync(settings: new Itcc.Agent.Tools.ToolRunnerSettings { ProgressKeepAlive = every, KeepAliveTime = time }, updates: slow);
        t.AddTool(WindowsUpdateTools.Install, kind: "native", paramsSchema: Schema(WindowsUpdateTools.Install), timeoutS: 7200);
        var running = Task.Run(() => Run(t, 85, WindowsUpdateTools.Install, new JsonObject { ["kb_ids"] = new JsonArray("KB5043937", "KB890830") }));
        try
        {
            // The second install is waiting (starting, the first install and the second download are posted) and the
            // keep-alive waits for its next look.
            await Eventually.TrueAsync(() => slow.Waiting && t.Server.ProgressOf("85").Count == 3 && time.Armed > 0, "the second install to start");
            Assert.Equal(["starting", "installed KB5043937 (succeeded)", "downloaded 2 of 3: KB890830"], t.Server.ProgressOf("85").Select(p => (string)p["message"]!));
            Assert.Equal([10, 36, 63], t.Server.ProgressOf("85").Select(p => (int)p["percent"]!));
            time.Advance(every - TimeSpan.FromSeconds(1));                   // not yet 4 minutes since the last post: nothing
            await Task.Delay(100);
            Assert.Equal(3, t.Server.ProgressOf("85").Count);
            time.Advance(TimeSpan.FromSeconds(1));
            await Eventually.TrueAsync(() => t.Server.ProgressOf("85").Count == 4, "keep-alive 1");
            for (var step = 2; step <= 3; step++)
            {
                time.Advance(every);
                await Eventually.TrueAsync(() => t.Server.ProgressOf("85").Count == 3 + step, $"keep-alive {step}");
            }
            var repeats = t.Server.ProgressOf("85").Skip(3).ToList();
            Assert.Equal(["downloaded 2 of 3: KB890830 (still running, 4 minutes)", "downloaded 2 of 3: KB890830 (still running, 8 minutes)",
                "downloaded 2 of 3: KB890830 (still running, 12 minutes)"], repeats.Select(p => (string)p["message"]!));
            Assert.All(repeats, p => Assert.Equal(63, (int)p["percent"]!));
            Assert.All(repeats, p => Assert.Equal(1, (int)p["attempt"]!));
        }
        finally
        {
            gate.Set();
        }
        var result = await running;
        Assert.Equal("succeeded", (string)result["status"]!);
        var posts = t.Server.ProgressOf("85");
        Assert.Equal(7, posts.Count);                                         // 3 before the wait, 3 repeats, the second install's own
        Assert.Equal("installed KB890830 (succeeded)", (string)posts[^1]["message"]!);
        Assert.Equal(90, (int)posts[^1]["percent"]!);

        // The run is over: moving the clock on posts nothing more, and the result was the last thing the server got.
        time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(100);
        Assert.Equal(7, t.Server.ProgressOf("85").Count);
        Assert.Equal(0, time.Armed);
        Assert.Equal("result", t.Server.JobPostsInOrder("85")[^1]);
    }

    /// <summary>FakeUpdateAgent whose installs wait for a gate.</summary>
    /// <param name="waitFrom">The first install call (1-based) that waits for the gate; the ones before it return at once.</param>
    private sealed class SlowInstallAgent(FakeUpdateAgent inner, ManualResetEventSlim gate, int waitFrom = 1) : IUpdateAgent
    {
        private int _installs;
        private volatile bool _waiting;
        /// <summary>An install call is waiting for the gate now.</summary>
        public bool Waiting => _waiting;

        public UpdateSearch Search(bool hidden) => inner.Search(hidden);
        public bool RebootRequired() => inner.RebootRequired();
        public (DateTimeOffset? LastSearch, DateTimeOffset? LastInstall) LastResults() => inner.LastResults();
        public (bool Pending, IReadOnlyList<string> Reasons) PendingRebootKeys() => inner.PendingRebootKeys();
        public InstallerState Installer() => inner.Installer();
        public UpdateItemOutcome Download(UpdateSearch search, string updateId) => inner.Download(search, updateId);
        public UpdateItemOutcome Install(UpdateSearch search, string updateId)
        {
            if (Interlocked.Increment(ref _installs) >= waitFrom)
            {
                _waiting = true;
                gate.Wait(TimeSpan.FromSeconds(60));
                _waiting = false;
            }
            return inner.Install(search, updateId);
        }
        public void SetHidden(UpdateSearch search, string updateId, bool hidden) => inner.SetHidden(search, updateId, hidden);
    }
}
