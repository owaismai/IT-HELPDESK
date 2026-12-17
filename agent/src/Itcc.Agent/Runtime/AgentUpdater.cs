// The agent half of a self-update (task 0.6, planning/03 6.5): native tool sys.agent_update {version}. Only the build the
// SIGNED manifest's agent entry offers, and only exactly that version, is fetched: every file of agent.files from
// GET /agent/v1/agent-builds/<version>/<name> (Range-resumable, X-ITCC-Sha256 checked) into <data>\packages\_agent\<version>\,
// each hashed against the manifest; then copied into versions\.staging-<version>-<random>\ next to the real folder, hashed
// again, and only then renamed to versions\<version>\ (so a failed or wrong download leaves nothing in versions\). Then
// versions\pending.json {version, at} is written. The tool runner reports the job result FIRST and then ends the agent with
// exit code 75 (AgentExitCodes.UpdatePending); ITCC Host, which reads pending.json every 5 s, switches to the new version as
// soon as the agent has exited, and commits it after its first accepted heartbeat or rolls back after 5 minutes without one.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;
using Itcc.Shared;
using Itcc.Shared.Config;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public static class AgentExitCodes
{
    /// <summary>The agent ended so ITCC Host can switch to the version in versions\pending.json (Itcc.Host HostDecision.UpdateExitCode).</summary>
    public const int UpdatePending = 75;
}

public sealed class AgentUpdater(AgentPaths paths, ManifestStore manifests, ResumableDownloader? downloader, IClock clock, ILogger logger, string? runningVersion = null,
    Func<CancellationToken, Task<bool>>? refreshManifest = null)
{
    public const string AgentExe = "itcc-agent.exe";
    public const string HostExe = "itcc-host.exe";
    public const string HelperExe = "itcc-helper.exe";

    public string RunningVersion { get; } = runningVersion ?? AgentInfo.Version;
    public string PendingFile => Path.Combine(paths.Versions, "pending.json");
    public string DownloadFolderOf(string version) => Path.Combine(paths.Packages, "_agent", version);

    /// <summary>A version names a folder: the same rule as ITCC Host (plain letters, digits, . - _, at most 40, no "..").</summary>
    public static bool IsPlainVersion(string? v) => v is { Length: > 0 and <= 40 } && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
        && !v.Contains("..", StringComparison.Ordinal) && v.Trim('.').Length > 0;

    public async Task<NativeOutcome> UpdateAsync(JsonObject parameters, CancellationToken ct)
    {
        var version = parameters["version"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        if (!IsPlainVersion(version)) return Fail("bad_params: version must be a plain version like 0.5.0");
        if (version == RunningVersion) return Fail($"already_current: this agent is already version {version}");

        var (build, why, _) = manifests.AgentBuild();
        if ((build is null || build.Version != version) && refreshManifest is not null)
        {
            // The stored manifest may be older than the job (the server offers a new build, then queues the update): fetch it once.
            logger.LogInformation("The stored manifest does not offer agent {Version}; fetching the manifest again", version);
            await refreshManifest(ct);
            (build, why, _) = manifests.AgentBuild();
        }
        if (build is null) return Fail($"version_not_offered: {why}");
        if (build.Version != version) return Fail($"version_not_offered: the signed manifest offers agent {build.Version}, not {version}");
        var names = build.Files.Select(f => f.Name).ToList();
        if (names.Any(n => !ToolStore.IsSafeName(n))) return Fail("incomplete_build: a file name in the manifest's agent entry is not plain [A-Za-z0-9._-] text");
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return Fail("incomplete_build: the manifest's agent entry names a file twice");
        foreach (var needed in new[] { AgentExe, HostExe })
        {
            if (!names.Contains(needed, StringComparer.OrdinalIgnoreCase)) return Fail($"incomplete_build: agent {version} in the manifest has no {needed}");
        }
        if (!names.Contains(HelperExe, StringComparer.OrdinalIgnoreCase))
            logger.LogWarning("Agent build {Version} has no {Helper}: signed-in users get no ITCC helper with it", version, HelperExe);

        var target = Path.Combine(paths.Versions, version!);
        var reused = Directory.Exists(target) && await AllMatchAsync(target, build, ct);
        if (!reused)
        {
            if (downloader is null) return Fail("agent_error: this agent cannot download (no server connection set up)");
            var downloads = DownloadFolderOf(version!);
            Directory.CreateDirectory(downloads);
            FolderAcl.RestrictToSystemAndAdmins(Path.GetDirectoryName(downloads)!);
            foreach (var f in build.Files)
            {
                var spec = new DownloadSpec($"/agent/v1/agent-builds/{Uri.EscapeDataString(version!)}/{Uri.EscapeDataString(f.Name)}", Path.Combine(downloads, f.Name),
                    f.Sha256, f.Size, "sha256_mismatch", "too_large", $"agent {version} file {f.Name}");
                var got = await downloader.GetAsync(spec, null, ct);
                if (!got.Ok) return Fail(got.Error!);
            }
            var installed = await InstallAsync(downloads, target, build, ct);
            if (installed is not null) return Fail(installed);
            try { Directory.Delete(downloads, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var at = clock.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        AtomicFile.WriteAllText(PendingFile, new JsonObject { ["version"] = version, ["at"] = at }.ToJsonString());
        logger.LogWarning("Agent {Version} is ready in {Folder}{Reused}; pending.json written: ITCC Host switches to it once this agent exits",
            version, target, reused ? " (already there)" : "");
        return new NativeOutcome(new JsonObject
        {
            ["ok"] = true,
            ["pending_version"] = version,
            ["from_version"] = RunningVersion,
            ["channel"] = build.Channel,
            ["files"] = new JsonArray(names.Select(n => (JsonNode?)n).ToArray()),
            ["reused"] = reused,
            ["at"] = at,
        }, null, ExitForUpdate: true);
    }

    /// <summary>Copies the checked files into a staging folder beside versions\&lt;v&gt;, hashes them again, then renames it into place.</summary>
    private async Task<string?> InstallAsync(string downloads, string target, ManifestAgentBuild build, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Versions);
        var staging = Path.Combine(paths.Versions, $".staging-{build.Version}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var f in build.Files) File.Copy(Path.Combine(downloads, f.Name), Path.Combine(staging, f.Name), overwrite: true);
            if (!await AllMatchAsync(staging, build, ct)) return $"sha256_mismatch: the copy of agent {build.Version} in {paths.Versions} does not match the signed manifest";
            if (Directory.Exists(target))
            {
                logger.LogWarning("{Target} exists but does not match the signed manifest; replacing it", target);
                Directory.Delete(target, recursive: true);
            }
            Directory.Move(staging, target);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"install_failed: could not place agent {build.Version} in {paths.Versions}: {e.Message}";
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Deletes pending.json (the run's result was not good, so ITCC Host must not switch).</summary>
    public void CancelPending()
    {
        try
        {
            if (File.Exists(PendingFile)) File.Delete(PendingFile);
            logger.LogWarning("pending.json removed: the agent update's result was not good, so ITCC Host stays on {Version}", RunningVersion);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Could not remove {File}: {Error}", PendingFile, e.Message);
        }
    }

    private static async Task<bool> AllMatchAsync(string folder, ManifestAgentBuild build, CancellationToken ct)
    {
        foreach (var f in build.Files)
        {
            var file = Path.Combine(folder, f.Name);
            if (!File.Exists(file) || new FileInfo(file).Length != f.Size || await ResumableDownloader.HashFileAsync(file, ct) != f.Sha256) return false;
        }
        return true;
    }

    private NativeOutcome Fail(string error)
    {
        logger.LogWarning("Agent update not done: {Error}", error);
        return new NativeOutcome(null, error);
    }

    // ---- itcc-agent update-check ---------------------------------------------------------------------------------------

    /// <summary>What `itcc-agent update-check` prints: the running version, the manifest's agent entry, and the host's files.</summary>
    public JsonObject Describe()
    {
        var (build, why, manifestVersion) = manifests.AgentBuild();
        var o = new JsonObject
        {
            ["running_version"] = RunningVersion,
            ["manifest_version"] = manifestVersion,
            ["offered"] = build?.ToJson(),
            ["offered_note"] = build is null ? why : null,
            ["update_available"] = build is not null && build.Version != RunningVersion,
            ["current"] = ReadJson(Path.Combine(paths.Versions, "current.json")),
            ["pending"] = ReadJson(PendingFile),
            ["last_rollback"] = ReadJson(Path.Combine(paths.Versions, "rollback.json")),
            ["last_commit"] = ReadJson(Path.Combine(paths.Versions, "committed.json")),
        };
        if (build is not null)
        {
            var folder = Path.Combine(paths.Versions, build.Version);
            o["offered_folder_present"] = Directory.Exists(folder);
        }
        return o;
    }

    /// <summary>
    /// The installer's step (itcc-agent set-current): versions\current.json = {version} of this agent (no trial, no previous),
    /// and any pending.json removed, as install.ps1 does. Returns the file written.
    /// </summary>
    public static string WriteCurrent(AgentPaths paths, string version)
    {
        if (!IsPlainVersion(version)) throw new ArgumentException($"'{version}' is not a plain version");
        Directory.CreateDirectory(paths.Versions);
        var file = Path.Combine(paths.Versions, "current.json");
        AtomicFile.WriteAllText(file, new JsonObject { ["version"] = version }.ToJsonString());
        var pending = Path.Combine(paths.Versions, "pending.json");
        if (File.Exists(pending)) File.Delete(pending);
        return file;
    }

    internal static JsonObject? ReadJson(string file)
    {
        try
        {
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new JsonObject { ["unreadable"] = e.Message };
        }
    }
}
