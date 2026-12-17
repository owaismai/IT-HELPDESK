// Self-update (task 0.6, agent half) against the fake server: sys.agent_update {version} takes only the build the signed
// manifest's agent entry offers, downloads every file (hash-checked) into versions\<version>\, writes pending.json, reports
// the result and only then asks the agent to end with exit code 75; ITCC Host's snapshot of those files then switches (after
// the agent ended, or after its grace). Plus the agent_update events after a rollback / commit, update-check and set-current.
using System.Text.Json.Nodes;
using Itcc.Agent.Runtime;
using Itcc.Agent.Tools;
using Itcc.Host;
using Itcc.Shared;

namespace Itcc.Agent.Tests;

public class AgentUpdateTests
{
    private const string NewVersion = "0.9.1";
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    private static readonly JsonObject UpdateSchema = Obj("""{"type":"object","properties":{"version":{"type":"string","pattern":"^[0-9A-Za-z._-]{1,40}$","maxLength":40}},"required":["version"],"additionalProperties":false}""");

    private sealed class Exits
    {
        public List<(int Code, string Why, int ResultsAtThatTime)> Calls { get; } = [];
    }

    /// <summary>An agent with sys.agent_update in its manifest and a recorder for the exit it asks for.</summary>
    private static async Task<(ToolRig T, Exits Exits)> RigAsync()
    {
        var t = await ToolRig.CreateAsync();
        t.AddTool(NativeTools.AgentUpdate, kind: "native", paramsSchema: UpdateSchema, verify: Obj("""{"kind":"output_schema"}"""), timeoutS: 900);
        var exits = new Exits();
        t.Rig.Options.RequestExit = (code, why) => exits.Calls.Add((code, why, t.Server.Results.Count));
        return (t, exits);
    }

    /// <summary>Serves a build and offers it in the signed manifest. <paramref name="files"/>: name → bytes.</summary>
    private static Dictionary<string, byte[]> OfferBuild(ToolRig t, string version, params string[] names)
    {
        var files = new Dictionary<string, byte[]>();
        var list = new JsonArray();
        var seed = 3;
        foreach (var name in names.Length == 0 ? [AgentUpdater.AgentExe, AgentUpdater.HostExe, AgentUpdater.HelperExe] : names)
        {
            var bytes = new byte[20_000 + seed];
            new Random(seed++).NextBytes(bytes);
            files[name] = bytes;
            t.Server.AgentBuilds[(version, name)] = bytes;
            list.Add(new JsonObject { ["name"] = name, ["sha256"] = Sha256.Hex(bytes), ["size"] = bytes.Length });
        }
        t.Server.ManifestAgent = new JsonObject { ["version"] = version, ["channel"] = "stable", ["files"] = list };
        t.Server.ManifestVersion++;
        return files;
    }

    private static JsonObject Job(ToolRig t, long id, string version) =>
        t.Job(id, NativeTools.AgentUpdate, kind: "native", parameters: new JsonObject { ["version"] = version }, timeoutS: 900);

    private static string VersionDir(ToolRig t, string version) => Path.Combine(t.Rig.Paths.Versions, version);
    private static string PendingFile(ToolRig t) => Path.Combine(t.Rig.Paths.Versions, "pending.json");

    private static void AssertNothingInstalled(ToolRig t)
    {
        Assert.False(File.Exists(PendingFile(t)));
        Assert.False(Directory.Exists(VersionDir(t, NewVersion)));
        if (Directory.Exists(t.Rig.Paths.Versions)) Assert.Empty(Directory.GetDirectories(t.Rig.Paths.Versions));   // no staging left either
    }

    [Fact]
    public async Task Update_downloads_the_offered_build_writes_pending_reports_then_asks_to_exit()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        var files = OfferBuild(t, NewVersion);

        var (result, entry) = await t.RunAsync(Job(t, 61, NewVersion));

        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(NewVersion, (string)result["output"]!["pending_version"]!);
        Assert.Equal(AgentInfo.Version, (string)result["output"]!["from_version"]!);
        Assert.True((bool)result["verify"]!["ok"]!);
        Assert.True(entry.Reported);
        foreach (var (name, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(VersionDir(t, NewVersion), name)));
        var pending = Obj(File.ReadAllText(PendingFile(t)));
        Assert.Equal(NewVersion, (string)pending["version"]!);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", (string)pending["at"]!);
        Assert.Equal(3, t.Server.RequestsTo($"/agent/v1/agent-builds/{NewVersion}/itcc-agent.exe").Count()
            + t.Server.RequestsTo($"/agent/v1/agent-builds/{NewVersion}/itcc-host.exe").Count()
            + t.Server.RequestsTo($"/agent/v1/agent-builds/{NewVersion}/itcc-helper.exe").Count());
        Assert.False(Directory.Exists(t.Rig.Parts.Updater.DownloadFolderOf(NewVersion)));     // the download copy is cleaned up

        // The result was posted first, then the exit asked for, with the code ITCC Host knows.
        var exit = Assert.Single(exits.Calls);
        Assert.Equal(AgentExitCodes.UpdatePending, exit.Code);
        Assert.Equal(HostDecision.UpdateExitCode, exit.Code);
        Assert.Equal(1, exit.ResultsAtThatTime);
        Assert.True(t.Rig.Parts.Runner.ExitRequested);

        // The poller takes no more work.
        var polls = t.Server.RequestsTo("/agent/v1/jobs/next").Count();
        Assert.Null(await t.Rig.Parts.Poller.PollOnceAsync(CancellationToken.None));
        Assert.Equal(polls, t.Server.RequestsTo("/agent/v1/jobs/next").Count());

        // ITCC Host picks it up: wait while the agent is still running (grace), switch once it has ended or the grace is over.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        File.WriteAllText(Path.Combine(t.Rig.Paths.Versions, "current.json"), """{"version":"0.4.0"}""");
        var running = HostWorker.ReadSnapshot(t.Rig.Paths.ProgramDir, t.Rig.Paths.DataDir, now, childRunning: true);
        Assert.Equal(NewVersion, running.PendingVersion);
        Assert.True(running.PendingExeExists);
        Assert.Equal(HostAction.WaitForAgentExit, HostDecision.Decide(running));
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(HostWorker.ReadSnapshot(t.Rig.Paths.ProgramDir, t.Rig.Paths.DataDir, now, childRunning: false)));
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(HostWorker.ReadSnapshot(t.Rig.Paths.ProgramDir, t.Rig.Paths.DataDir, now + 125, childRunning: true)));
    }

    [Fact]
    public async Task A_manifest_without_an_agent_entry_or_with_another_version_is_version_not_offered()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        var (none, _) = await t.RunAsync(Job(t, 62, NewVersion));
        Assert.Equal("failed", (string)none!["status"]!);
        Assert.Equal("version_not_offered: the signed manifest offers no agent build", (string)none["error"]!);

        OfferBuild(t, "0.9.2");
        var (other, _) = await t.RunAsync(Job(t, 63, NewVersion));
        Assert.Equal("version_not_offered: the signed manifest offers agent 0.9.2, not 0.9.1", (string)other!["error"]!);
        Assert.DoesNotContain(t.Server.Requests, r => r.Path.StartsWith("/agent/v1/agent-builds/", StringComparison.Ordinal));
        AssertNothingInstalled(t);
        Assert.Empty(exits.Calls);
        Assert.False(t.Rig.Parts.Runner.ExitRequested);
    }

    [Fact]
    public async Task The_running_version_and_a_build_without_agent_or_host_are_refused()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        OfferBuild(t, AgentInfo.Version);
        var (same, _) = await t.RunAsync(Job(t, 64, AgentInfo.Version));
        Assert.Equal($"already_current: this agent is already version {AgentInfo.Version}", (string)same!["error"]!);

        OfferBuild(t, NewVersion, AgentUpdater.AgentExe, AgentUpdater.HelperExe);
        var (noHost, _) = await t.RunAsync(Job(t, 65, NewVersion));
        Assert.Equal($"incomplete_build: agent {NewVersion} in the manifest has no itcc-host.exe", (string)noHost!["error"]!);
        OfferBuild(t, NewVersion, AgentUpdater.HostExe);
        await t.Rig.Parts.Manifest.RefreshAsync(CancellationToken.None);    // the heartbeat's manifest sync (same version offered, new content)
        var (noAgent, _) = await t.RunAsync(Job(t, 66, NewVersion));
        Assert.Equal($"incomplete_build: agent {NewVersion} in the manifest has no itcc-agent.exe", (string)noAgent!["error"]!);
        AssertNothingInstalled(t);
        Assert.Empty(exits.Calls);
    }

    [Fact]
    public async Task A_file_whose_hash_differs_fails_and_leaves_nothing_in_versions()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        OfferBuild(t, NewVersion);
        var good = t.Server.AgentBuilds[(NewVersion, AgentUpdater.HostExe)];
        var bad = (byte[])good.Clone();
        bad[100] ^= 0xFF;
        // The server's header is right (the manifest's hash), the bytes it sends are not.
        t.Server.Override = r => r.Path == $"/agent/v1/agent-builds/{NewVersion}/{AgentUpdater.HostExe}"
            ? new FakeResponse(200) { Raw = bad, ContentType = "application/octet-stream", Headers = new() { ["X-ITCC-Sha256"] = Sha256.Hex(good) } }
            : null;

        var (result, _) = await t.RunAsync(Job(t, 67, NewVersion));

        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith($"sha256_mismatch: the downloaded agent {NewVersion} file itcc-host.exe has sha256", (string)result["error"]!);
        AssertNothingInstalled(t);
        Assert.Empty(exits.Calls);
        Assert.False(t.Rig.Parts.Runner.ExitRequested);
    }

    [Fact]
    public async Task A_missing_file_on_the_server_fails_the_update()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        OfferBuild(t, NewVersion);
        t.Server.AgentBuilds.TryRemove((NewVersion, AgentUpdater.HelperExe), out var _);
        var (result, _) = await t.RunAsync(Job(t, 68, NewVersion));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("download_failed: the server answered 404 not_found for agent 0.9.1 file itcc-helper.exe", (string)result["error"]!);
        AssertNothingInstalled(t);
        Assert.Empty(exits.Calls);
    }

    [Fact]
    public async Task A_folder_that_already_holds_the_build_is_reused_without_a_download()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        var files = OfferBuild(t, NewVersion);
        Directory.CreateDirectory(VersionDir(t, NewVersion));
        foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(VersionDir(t, NewVersion), name), bytes);
        var (result, _) = await t.RunAsync(Job(t, 69, NewVersion));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.True((bool)result["output"]!["reused"]!);
        Assert.DoesNotContain(t.Server.Requests, r => r.Path.StartsWith("/agent/v1/agent-builds/", StringComparison.Ordinal));
        Assert.Single(exits.Calls);
    }

    [Fact]
    public async Task Run_tool_refuses_the_update_tool()
    {
        var (t, exits) = await RigAsync();
        using var _ = t;
        OfferBuild(t, NewVersion);
        var r = await t.Rig.Parts.Runner.RunLocalAsync(NativeTools.AgentUpdate, "1", new JsonObject { ["version"] = NewVersion }, online: true, CancellationToken.None);
        Assert.StartsWith("job_only: ", (string)r["error"]!);
        AssertNothingInstalled(t);
        Assert.Empty(exits.Calls);
    }

    [Fact]
    public async Task Update_check_shows_the_offered_build_against_the_running_one()
    {
        var (t, _) = await RigAsync();
        using var __ = t;
        await t.Rig.Parts.Manifest.RefreshAsync(CancellationToken.None);
        var nothing = t.Rig.Parts.Updater.Describe();
        Assert.Equal(AgentInfo.Version, (string)nothing["running_version"]!);
        Assert.Null(nothing["offered"]);
        Assert.Equal("the signed manifest offers no agent build", (string)nothing["offered_note"]!);
        Assert.False((bool)nothing["update_available"]!);

        OfferBuild(t, NewVersion);
        await t.Rig.Parts.Manifest.RefreshAsync(CancellationToken.None);
        var offered = t.Rig.Parts.Updater.Describe();
        Assert.Equal(NewVersion, (string)offered["offered"]!["version"]!);
        Assert.Equal("stable", (string)offered["offered"]!["channel"]!);
        Assert.Equal(3, offered["offered"]!["files"]!.AsArray().Count);
        Assert.True((bool)offered["update_available"]!);
        Assert.False((bool)offered["offered_folder_present"]!);
        Assert.Equal(t.Server.ManifestVersion, (long)offered["manifest_version"]!);
    }

    [Fact]
    public void Set_current_writes_current_json_drops_pending_and_the_host_reads_it()
    {
        using var dir = new TempDir();
        var paths = new Itcc.Shared.Config.AgentPaths(dir.Combine("data"), dir.Combine("program"));
        Directory.CreateDirectory(paths.Versions);
        File.WriteAllText(Path.Combine(paths.Versions, "pending.json"), """{"version":"0.9.9"}""");
        AgentUpdater.WriteCurrent(paths, "0.4.0");
        Assert.False(File.Exists(Path.Combine(paths.Versions, "pending.json")));
        var snapshot = HostWorker.ReadSnapshot(paths.ProgramDir, paths.DataDir, 1_760_000_000, childRunning: false);
        Assert.Equal(new CurrentVersion("0.4.0"), snapshot.Current);
        Assert.Null(snapshot.PendingVersion);
        Assert.Throws<ArgumentException>(() => AgentUpdater.WriteCurrent(paths, "../x"));
    }

    [Fact]
    public async Task Rollback_and_commit_records_are_reported_once_as_agent_update_events()
    {
        using var t = await ToolRig.CreateAsync();
        var versions = t.Rig.Paths.Versions;
        Directory.CreateDirectory(versions);
        var at = DateTimeOffset.UtcNow.AddMinutes(-3).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        File.WriteAllText(Path.Combine(versions, "rollback.json"), $$"""{"from":"0.9.1","to":"0.4.0","reason":"no accepted heartbeat within 5 minutes of the switch","at":"{{at}}"}""");

        // Reported after an accepted heartbeat (Heartbeat calls AgentUpdateEvents), and only once.
        await t.Rig.Parts.Heartbeat.BeatOnceAsync(CancellationToken.None);
        await t.Rig.Parts.Heartbeat.BeatOnceAsync(CancellationToken.None);
        var rolled = Assert.Single(t.Server.Events, e => (string?)e["kind"] == "agent_update");
        Assert.Equal("rolled_back", (string)rolled["data"]!["result"]!);
        Assert.Equal("0.9.1", (string)rolled["data"]!["from"]!);
        Assert.Equal("0.4.0", (string)rolled["data"]!["to"]!);
        Assert.Equal("no accepted heartbeat within 5 minutes of the switch", (string)rolled["data"]!["reason"]!);

        File.WriteAllText(Path.Combine(versions, "committed.json"), $$"""{"version":"0.9.2","previous":"0.4.0","at":"{{at}}"}""");
        await t.Rig.Parts.UpdateEvents.ReportAsync(CancellationToken.None);
        await t.Rig.Parts.UpdateEvents.ReportAsync(CancellationToken.None);
        var updates = t.Server.Events.Where(e => (string?)e["kind"] == "agent_update").ToList();
        Assert.Equal(2, updates.Count);
        Assert.Equal("committed", (string)updates[1]["data"]!["result"]!);
        Assert.Equal("0.4.0", (string)updates[1]["data"]!["from"]!);
        Assert.Equal("0.9.2", (string)updates[1]["data"]!["to"]!);
        Assert.True(File.Exists(t.Rig.Parts.UpdateEvents.StateFile));

        // A new rollback (another time) is news again; one older than 7 days is only remembered.
        var old = DateTimeOffset.UtcNow.AddDays(-8).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        File.WriteAllText(Path.Combine(versions, "rollback.json"), $$"""{"from":"0.9.3","to":"0.9.2","reason":"x","at":"{{old}}"}""");
        await t.Rig.Parts.UpdateEvents.ReportAsync(CancellationToken.None);
        Assert.Equal(2, t.Server.Events.Count(e => (string?)e["kind"] == "agent_update"));
        Assert.Contains(old, File.ReadAllText(t.Rig.Parts.UpdateEvents.StateFile));
    }

    [Fact]
    public void Agent_entry_with_a_broken_file_is_unusable()
    {
        Assert.Equal("the signed manifest offers no agent build", ManifestAgentBuild.From(null).Error);
        Assert.Equal("the manifest's agent entry has no version", ManifestAgentBuild.From(Obj("""{"files":[]}""")).Error);
        Assert.Equal("the manifest's agent entry 1.0.0 lists no files", ManifestAgentBuild.From(Obj("""{"version":"1.0.0","files":[]}""")).Error);
        Assert.Equal("the manifest's agent entry 1.0.0 has a file without name, sha256 or size",
            ManifestAgentBuild.From(Obj("""{"version":"1.0.0","files":[{"name":"itcc-agent.exe","sha256":"abc","size":1}]}""")).Error);
        var ok = ManifestAgentBuild.From(Obj($$"""{"version":"1.0.0","channel":"pilot","files":[{"name":"itcc-agent.exe","sha256":"{{new string('a', 64)}}","size":5}]}""")).Build!;
        Assert.Equal("pilot", ok.Channel);
        Assert.Equal(5, ok.Files.Single().Size);
    }
}
