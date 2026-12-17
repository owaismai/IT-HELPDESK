// Own packages (task 0.5b) against the fake server: a job whose params carry package_file + sha256 gets the file from
// GET /agent/v1/packages/<item_id>, checked three ways (signed manifest, job param, X-ITCC-Sha256), stored under
// packages\<item_id>\, and its path passed as params.package_path; cached by hash, resumed with Range after a broken
// connection, refused when larger than the manifest says; progress milestones for big files. Phase 2: the second package
// (the ITCC mirror, mirror_item_id + mirror_file + mirror_sha256 -> params.mirror_path) for app.install_m365 v2, checked
// against the real tool.json's params_schema.
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Shared;

namespace Itcc.Agent.Tests;

public class PackageDownloadTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>app.install's params_schema (tools/app.install/1/tool.json), the parts the agent sees.</summary>
    internal static readonly JsonObject AppInstallSchema = Obj("""
        {"type":"object","properties":{
          "item_id":{"type":"string","pattern":"^[1-9][0-9]{0,11}$","maxLength":12},
          "kind":{"enum":["winget","package"]},
          "package_file":{"type":"string","pattern":"^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$","maxLength":120},
          "sha256":{"type":"string","pattern":"^[0-9a-f]{64}$","maxLength":64},
          "installer_type":{"enum":["msi","exe","msix"]},
          "silent_args":{"type":"string","maxLength":1000},
          "detection":{"type":"string","maxLength":8000},
          "package_path":{"type":"string","maxLength":400}},
         "required":["item_id","kind"],"additionalProperties":false}
        """);

    private static byte[] Bytes(int length, int seed = 1)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    /// <summary>Serves the package and lists it in the signed manifest (size and sha256 may be overridden to make them disagree).</summary>
    private static string AddPackage(ToolRig t, string id, byte[] bytes, string file = "ACME_ERP_4.2.msi", long? size = null, string? sha = null)
    {
        var hash = sha ?? Sha256.Hex(bytes);
        t.Server.Packages[id] = bytes;
        t.Server.ManifestPackages.Add(new JsonObject { ["id"] = long.Parse(id), ["sha256"] = hash, ["size"] = size ?? bytes.Length, ["filename"] = file, ["installer_type"] = "msi" });
        t.Server.ManifestVersion++;
        return hash;
    }

    private static JsonObject Params(string id, string sha, string file = "ACME_ERP_4.2.msi") => new()
    {
        ["item_id"] = id, ["kind"] = "package", ["package_file"] = file, ["sha256"] = sha, ["installer_type"] = "msi", ["silent_args"] = "ALLUSERS=1",
    };

    private static async Task<ToolRig> RigAsync(ToolRunnerSettings? settings = null)
    {
        var t = await ToolRig.CreateAsync(settings: settings);
        t.AddTool("app.install", paramsSchema: AppInstallSchema, timeoutS: 1800);
        return t;
    }

    private static string PackagePath(ToolRig t, string id, string file = "ACME_ERP_4.2.msi") => Path.Combine(t.Rig.Paths.Packages, id, file);

    [Fact]
    public async Task Package_is_downloaded_checked_and_passed_as_package_path_then_used_from_the_cache()
    {
        using var t = await RigAsync();
        var bytes = Bytes(300_000);
        var sha = AddPackage(t, "7", bytes);

        var (result, _) = await t.RunAsync(t.Job(31, "app.install", parameters: Params("7", sha)));

        Assert.Equal("succeeded", (string)result!["status"]!);
        var call = Assert.Single(t.Runner.Calls);
        var passed = JsonNode.Parse(call.ParamsJson)!.AsObject();
        Assert.Equal(PackagePath(t, "7"), (string)passed["package_path"]!);
        Assert.Equal("7", (string)passed["item_id"]!);
        Assert.Equal(bytes, File.ReadAllBytes(PackagePath(t, "7")));
        Assert.False(File.Exists(ResumableDownloader.PartPathOf(PackagePath(t, "7"))));
        var download = Assert.Single(t.Server.RequestsTo("/agent/v1/packages/7"));
        Assert.NotNull(download.DeviceHeader);                               // signed like every agent request
        Assert.Null(download.Range);
        Assert.Empty(t.Server.Problems);

        // The same package again: the stored file has the right hash, so nothing is downloaded.
        await t.RunAsync(t.Job(32, "app.install", parameters: Params("7", sha)));
        Assert.Single(t.Server.RequestsTo("/agent/v1/packages/7"));
        Assert.Equal(2, t.Runner.Calls.Count);

        // A stored file that was changed is fetched again.
        File.WriteAllBytes(PackagePath(t, "7"), Bytes(300_000, seed: 9));
        var (third, _) = await t.RunAsync(t.Job(33, "app.install", parameters: Params("7", sha)));
        Assert.Equal("succeeded", (string)third!["status"]!);
        Assert.Equal(2, t.Server.RequestsTo("/agent/v1/packages/7").Count());
        Assert.Equal(bytes, File.ReadAllBytes(PackagePath(t, "7")));
    }

    [Fact]
    public async Task Job_sha256_that_differs_from_the_signed_manifest_fails_package_hash_without_a_download()
    {
        using var t = await RigAsync();
        AddPackage(t, "7", Bytes(1000));
        var (result, entry) = await t.RunAsync(t.Job(34, "app.install", parameters: Params("7", new string('a', 64))));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("package_hash: the job's sha256", (string)result["error"]!);
        Assert.Null(result["started_at"]);                                   // nothing ran: the server may retry
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/7"));
        Assert.Empty(t.Runner.Calls);
        Assert.Null(entry.StartedAt);
    }

    [Fact]
    public async Task Header_that_differs_fails_package_hash_and_stores_nothing()
    {
        using var t = await RigAsync();
        var sha = AddPackage(t, "7", Bytes(5000));
        t.Server.DownloadShaHeader = new string('b', 64);
        var (result, _) = await t.RunAsync(t.Job(35, "app.install", parameters: Params("7", sha)));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("package_hash: the server's X-ITCC-Sha256 header", (string)result["error"]!);
        Assert.False(File.Exists(PackagePath(t, "7")));
        Assert.False(File.Exists(ResumableDownloader.PartPathOf(PackagePath(t, "7"))));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Served_bytes_that_do_not_hash_to_the_manifest_fail_package_hash_and_the_part_is_deleted()
    {
        using var t = await RigAsync();
        var good = Bytes(5000);
        var sha = AddPackage(t, "7", good);
        t.Server.Packages["7"] = Bytes(5000, seed: 2);                      // same size, other bytes
        t.Server.DownloadShaHeader = sha;                                    // and a header that lies
        var (result, _) = await t.RunAsync(t.Job(36, "app.install", parameters: Params("7", sha)));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("package_hash: the downloaded package ACME_ERP_4.2.msi (item 7) has sha256", (string)result["error"]!);
        Assert.False(File.Exists(PackagePath(t, "7")));
        Assert.False(File.Exists(ResumableDownloader.PartPathOf(PackagePath(t, "7"))));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Package_missing_from_the_manifest_or_named_differently_is_refused()
    {
        using var t = await RigAsync();
        var bytes = Bytes(1000);
        t.Server.Packages["8"] = bytes;                                      // served, but not in the signed manifest
        var (missing, _) = await t.RunAsync(t.Job(37, "app.install", parameters: Params("8", Sha256.Hex(bytes))));
        Assert.StartsWith("package_not_in_manifest: catalogue item 8 is not in the signed manifest's packages", (string)missing!["error"]!);

        var sha = AddPackage(t, "9", bytes, file: "right.msi");
        var (renamed, _) = await t.RunAsync(t.Job(38, "app.install", parameters: Params("9", sha, file: "other.msi")));
        Assert.StartsWith("package_not_in_manifest: the job's package_file other.msi", (string)renamed!["error"]!);
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/8"));
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/9"));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Package_path_from_the_server_is_refused()
    {
        using var t = await RigAsync();
        var sha = AddPackage(t, "7", Bytes(1000));
        var p = Params("7", sha);
        p["package_path"] = @"C:\Users\Public\evil.msi";
        var (result, _) = await t.RunAsync(t.Job(39, "app.install", parameters: p));
        Assert.Equal("bad_params: package_path is set by the agent, never by the job", (string)result!["error"]!);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task A_broken_download_resumes_with_Range_from_what_the_part_holds()
    {
        using var t = await RigAsync();
        var bytes = Bytes(400_000);
        var sha = AddPackage(t, "7", bytes);
        t.Server.DownloadCuts.Enqueue(150_000);                              // the first answer breaks after 150 000 bytes

        var (result, _) = await t.RunAsync(t.Job(40, "app.install", parameters: Params("7", sha)));

        Assert.Equal("succeeded", (string)result!["status"]!);
        var requests = t.Server.RequestsTo("/agent/v1/packages/7").ToList();
        Assert.Equal(2, requests.Count);
        Assert.Null(requests[0].Range);
        Assert.Matches("^bytes=[0-9]+-$", requests[1].Range!);
        var from = long.Parse(requests[1].Range!["bytes=".Length..^1]);
        Assert.InRange(from, 1, 150_000);
        Assert.Equal(bytes, File.ReadAllBytes(PackagePath(t, "7")));
        Assert.Single(t.Runner.Calls);
    }

    [Fact]
    public async Task A_file_larger_than_the_manifest_says_is_refused()
    {
        using var t = await RigAsync();
        var bytes = Bytes(10_000);
        var sha = AddPackage(t, "7", bytes, size: 9_000);
        var (result, _) = await t.RunAsync(t.Job(41, "app.install", parameters: Params("7", sha)));
        Assert.Equal("failed", (string)result!["status"]!);
        Assert.StartsWith("package_too_large: the server sends 10000 bytes", (string)result["error"]!);
        Assert.False(File.Exists(PackagePath(t, "7")));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Big_downloads_post_progress_at_25_50_and_75_percent_before_the_run()
    {
        using var t = await RigAsync(new ToolRunnerSettings { DownloadMilestonesAbove = 1000 });
        var sha = AddPackage(t, "7", Bytes(400_000));
        var (result, _) = await t.RunAsync(t.Job(42, "app.install", parameters: Params("7", sha)));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Single(t.Server.RequestsTo("/agent/v1/packages/7"));          // no resume: the progress posts did not stall it
        var percents = t.Server.Progress.Select(p => (int)p.Body["percent"]!).ToList();
        Assert.Equal([25, 50, 75, 10], percents);
        Assert.Equal("downloading ACME_ERP_4.2.msi: 25 %", (string)t.Server.Progress[0].Body["message"]!);

        // Small files (the default threshold is 50 MB) post no milestones.
        using var small = await RigAsync();
        var sha2 = AddPackage(small, "7", Bytes(400_000));
        await small.RunAsync(small.Job(43, "app.install", parameters: Params("7", sha2)));
        Assert.Equal([10], small.Server.Progress.Select(p => (int)p.Body["percent"]!));
    }

    [Fact]
    public async Task A_resumed_big_download_reports_each_milestone_once()
    {
        using var t = await RigAsync(new ToolRunnerSettings { DownloadMilestonesAbove = 1000 });
        var sha = AddPackage(t, "7", Bytes(400_000));
        t.Server.DownloadCuts.Enqueue(150_000);                              // breaks at 37 %: 25 is reported before the break
        var (result, _) = await t.RunAsync(t.Job(45, "app.install", parameters: Params("7", sha)));
        Assert.Equal("succeeded", (string)result!["status"]!);
        Assert.Equal(2, t.Server.RequestsTo("/agent/v1/packages/7").Count());
        Assert.Equal([25, 50, 75, 10], t.Server.Progress.Select(p => (int)p.Body["percent"]!));
    }

    [Fact]
    public void Milestones_are_reported_once_each_in_order_across_resumes_and_restarts()
    {
        var m = new DownloadMilestones(enabled: true);
        Assert.Empty(m.Reached(100, 1000));
        Assert.Equal([25], m.Reached(250, 1000));
        Assert.Empty(m.Reached(260, 1000));
        Assert.Empty(m.Reached(30, 1000));                                   // a restart from byte 0 (200 to a Range request)
        Assert.Empty(m.Reached(250, 1000));                                  // passing 25 again on the restart
        Assert.Equal([50, 75], m.Reached(800, 1000));                        // one read across two marks: both, in order
        Assert.Equal(75, m.LastReported);
        Assert.Empty(m.Reached(1000, 1000));
        Assert.Empty(new DownloadMilestones(enabled: false).Reached(1000, 1000));
        Assert.Empty(new DownloadMilestones(enabled: true).Reached(0, 0));
    }

    [Fact]
    public async Task Lease_lost_during_the_download_stops_it_and_nothing_runs()
    {
        using var t = await RigAsync(new ToolRunnerSettings { DownloadMilestonesAbove = 1000 });
        var sha = AddPackage(t, "7", Bytes(400_000));
        t.Server.LeaseLost = true;
        var (_, entry) = await t.RunAsync(t.Job(44, "app.install", parameters: Params("7", sha)));
        Assert.StartsWith("lease_lost:", entry.Result!.Error);
        Assert.True(entry.Reported);                                         // nothing more to send: the server moved on
        Assert.Empty(t.Runner.Calls);
        Assert.False(File.Exists(PackagePath(t, "7")));
    }

    [Fact]
    public async Task Run_tool_downloads_the_package_too_and_offline_uses_only_the_cache()
    {
        using var t = await RigAsync();
        var sha = AddPackage(t, "7", Bytes(2000));
        var offline = await t.Rig.Parts.Runner.RunLocalAsync("app.install", "1", Params("7", sha), online: false, CancellationToken.None);
        Assert.Equal("failed", (string)offline["status"]!);                  // no manifest stored yet, nothing downloaded
        var online = await t.Rig.Parts.Runner.RunLocalAsync("app.install", "1", Params("7", sha), online: true, CancellationToken.None);
        Assert.Equal("succeeded", (string)online["status"]!);
        Assert.Contains(PackagePath(t, "7").Replace("\\", "\\\\"), t.Runner.Calls.Single().ParamsJson);
        var again = await t.Rig.Parts.Runner.RunLocalAsync("app.install", "1", Params("7", sha), online: false, CancellationToken.None);
        Assert.Equal("succeeded", (string)again["status"]!);
        Assert.Single(t.Server.RequestsTo("/agent/v1/packages/7"));
    }

    [Fact]
    public void Package_params_are_checked_before_anything_is_fetched()
    {
        using var dir = new TempDir();
        var settings = new Itcc.Shared.Config.SettingsStore(dir.Combine("agent.json"));
        var store = new ManifestStore(dir.Combine("manifest.json"), settings);
        Assert.Empty(PackageStore.Check(Obj("""{"item_id":"7","kind":"winget","winget_id":"7zip.7zip"}"""), store).Needs);
        Assert.Equal("bad_params: package_file and sha256 go together", PackageStore.Check(Obj("""{"item_id":"7","package_file":"a.msi"}"""), store).Error);
        Assert.Equal("bad_params: a package job needs item_id (a catalogue item id)",
            PackageStore.Check(Obj($$"""{"package_file":"a.msi","sha256":"{{new string('a', 64)}}"}"""), store).Error);
        Assert.Equal("bad_params: package_file is not a plain file name",
            PackageStore.Check(Obj($$"""{"item_id":"7","package_file":"..\\a.msi","sha256":"{{new string('a', 64)}}"}"""), store).Error);
        Assert.StartsWith("package_not_in_manifest: ", PackageStore.Check(Obj($$"""{"item_id":"7","package_file":"a.msi","sha256":"{{new string('a', 64)}}"}"""), store).Error);
    }

    // ---- the second package: the ITCC mirror (tools/README.md "The ITCC mirror", app.install_m365 v2) -----------------

    private static async Task<ToolRig> M365RigAsync()
    {
        var t = await ToolRig.CreateAsync();
        var tool = RepoTools.ToolJson("app.install_m365", "2");                // the server team's params_schema, as it is
        Assert.True(tool["params_schema"]!["properties"]!.AsObject().ContainsKey("mirror_path"));
        t.AddTool("app.install_m365", version: "2", paramsSchema: tool["params_schema"]!.AsObject(), timeoutS: (int)tool["timeout_s"]!);
        return t;
    }

    /// <summary>A v2 job as the server fills it: the configuration (item 11) and, with a mirror, ODT's setup.exe (item 12).</summary>
    private static JsonObject M365Params(string configSha, string? mirrorSha, string mirrorId = "12", string mirrorFile = "setup.exe")
    {
        var p = new JsonObject
        {
            ["item_id"] = "11", ["kind"] = "m365config", ["package_file"] = "m365-business.xml", ["sha256"] = configSha,
            ["detection"] = """{"kind":"registry_exists","hive":"HKLM","path":"SOFTWARE\\Microsoft\\Office\\ClickToRun\\Configuration","value":"ProductReleaseIds"}""",
        };
        if (mirrorSha is not null) { p["mirror_item_id"] = mirrorId; p["mirror_file"] = mirrorFile; p["mirror_sha256"] = mirrorSha; }
        return p;
    }

    private static (string Config, string Mirror) AddM365Packages(ToolRig t, byte[] config, byte[] setup)
    {
        var c = AddPackage(t, "11", config, file: "m365-business.xml");
        var m = AddPackage(t, "12", setup, file: "setup.exe");
        return (c, m);
    }

    [Fact]
    public async Task Mirror_is_downloaded_as_a_second_package_and_passed_as_mirror_path()
    {
        using var t = await M365RigAsync();
        var config = Bytes(3000, seed: 3);
        var setup = Bytes(200_000, seed: 4);
        var (c, m) = AddM365Packages(t, config, setup);

        var (result, _) = await t.RunAsync(t.Job(51, "app.install_m365", version: "2", parameters: M365Params(c, m)));

        Assert.True((string?)result!["status"] == "succeeded", result.ToJsonString());
        var passed = JsonNode.Parse(Assert.Single(t.Runner.Calls).ParamsJson)!.AsObject();
        Assert.Equal(PackagePath(t, "11", "m365-business.xml"), (string)passed["package_path"]!);
        Assert.Equal(PackagePath(t, "12", "setup.exe"), (string)passed["mirror_path"]!);
        Assert.Equal(config, File.ReadAllBytes(PackagePath(t, "11", "m365-business.xml")));
        Assert.Equal(setup, File.ReadAllBytes(PackagePath(t, "12", "setup.exe")));
        Assert.NotNull(Assert.Single(t.Server.RequestsTo("/agent/v1/packages/12")).DeviceHeader);
        Assert.Single(t.Server.RequestsTo("/agent/v1/packages/11"));

        // Again: both come from the cache.
        await t.RunAsync(t.Job(52, "app.install_m365", version: "2", parameters: M365Params(c, m)));
        Assert.Single(t.Server.RequestsTo("/agent/v1/packages/12"));
        Assert.Equal(2, t.Runner.Calls.Count);

        // Without a mirror (the server has none): one package, no mirror_path.
        await t.RunAsync(t.Job(53, "app.install_m365", version: "2", parameters: M365Params(c, null)));
        Assert.False(JsonNode.Parse(t.Runner.Calls[^1].ParamsJson)!.AsObject().ContainsKey("mirror_path"));
    }

    [Fact]
    public async Task A_mirror_hash_that_differs_anywhere_fails_package_hash_and_nothing_runs()
    {
        using var t = await M365RigAsync();
        var (c, m) = AddM365Packages(t, Bytes(3000, seed: 3), Bytes(5000, seed: 4));

        // The job's mirror_sha256 is not the signed manifest's: refused before any download.
        var (job, _) = await t.RunAsync(t.Job(54, "app.install_m365", version: "2", parameters: M365Params(c, new string('c', 64))));
        Assert.Equal("failed", (string)job!["status"]!);
        Assert.StartsWith("package_hash: the job's mirror_sha256 cccc", (string)job["error"]!);
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/11"));
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/12"));

        // The served bytes are not what the manifest says: package_hash, the part is deleted, the script never starts.
        t.Server.Packages["12"] = Bytes(5000, seed: 5);
        t.Server.DownloadShaHeader = null;
        var (served, _) = await t.RunAsync(t.Job(55, "app.install_m365", version: "2", parameters: M365Params(c, m)));
        Assert.Equal("failed", (string)served!["status"]!);
        Assert.StartsWith("package_hash: the server's X-ITCC-Sha256 header", (string)served["error"]!);
        Assert.False(File.Exists(PackagePath(t, "12", "setup.exe")));
        Assert.False(File.Exists(ResumableDownloader.PartPathOf(PackagePath(t, "12", "setup.exe"))));
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task A_mirror_the_signed_manifest_does_not_list_fails_mirror_not_downloaded()
    {
        using var t = await M365RigAsync();
        var c = AddPackage(t, "11", Bytes(3000, seed: 3), file: "m365-business.xml");
        var setup = Bytes(5000, seed: 4);
        t.Server.Packages["12"] = setup;                                     // served, but not in the signed manifest
        var before = t.Server.RequestsTo("/agent/v1/manifest").Count();
        var (missing, _) = await t.RunAsync(t.Job(56, "app.install_m365", version: "2", parameters: M365Params(c, Sha256.Hex(setup))));
        Assert.Equal("failed", (string)missing!["status"]!);
        Assert.StartsWith("mirror_not_downloaded: the ITCC mirror the job names: catalogue item 12 is not in the signed manifest's packages", (string)missing["error"]!);
        Assert.True(t.Server.RequestsTo("/agent/v1/manifest").Count() > before);   // the manifest was fetched again first
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/11"));          // nothing downloaded, nothing ran
        Assert.Empty(t.Server.RequestsTo("/agent/v1/packages/12"));
        Assert.Empty(t.Runner.Calls);

        // Listed under another file name: the same.
        AddPackage(t, "12", setup, file: "setup.exe");
        var (renamed, _) = await t.RunAsync(t.Job(57, "app.install_m365", version: "2", parameters: M365Params(c, Sha256.Hex(setup), mirrorFile: "odt.exe")));
        Assert.StartsWith("mirror_not_downloaded: the ITCC mirror the job names: the job's mirror_file odt.exe", (string)renamed!["error"]!);
        Assert.Empty(t.Runner.Calls);
    }

    [Fact]
    public async Task Mirror_params_are_checked_and_mirror_path_from_the_server_is_refused()
    {
        using var t = await M365RigAsync();
        var (c, m) = AddM365Packages(t, Bytes(3000, seed: 3), Bytes(5000, seed: 4));
        var withPath = M365Params(c, m);
        withPath["mirror_path"] = @"C:\Users\Public\setup.exe";
        var (path, _) = await t.RunAsync(t.Job(58, "app.install_m365", version: "2", parameters: withPath));
        Assert.Equal("bad_params: mirror_path is set by the agent, never by the job", (string)path!["error"]!);

        var half = M365Params(c, m);
        half.Remove("mirror_sha256");
        var (partial, _) = await t.RunAsync(t.Job(59, "app.install_m365", version: "2", parameters: half));
        Assert.Equal("bad_params: mirror_file and mirror_sha256 go together", (string)partial!["error"]!);
        Assert.Empty(t.Runner.Calls);

        using var dir = new TempDir();
        var store = new ManifestStore(dir.Combine("manifest.json"), new Itcc.Shared.Config.SettingsStore(dir.Combine("agent.json")));
        // teams.provision_new v2: mirror_item_id names the mirror, its file is the job's one package (item_id ...): no second package.
        Assert.Empty(PackageStore.Check(Obj("""{"mirror_item_id":"12"}"""), store).Needs);
        Assert.Equal("bad_params: a mirrored file needs mirror_item_id (a catalogue item id)",
            PackageStore.Check(Obj($$"""{"mirror_file":"setup.exe","mirror_sha256":"{{new string('a', 64)}}"}"""), store).Error);
        Assert.Equal("bad_params: mirror_file is not a plain file name",
            PackageStore.Check(Obj($$"""{"mirror_item_id":"12","mirror_file":"..\\setup.exe","mirror_sha256":"{{new string('a', 64)}}"}"""), store).Error);
    }
}
