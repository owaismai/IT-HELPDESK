// Own packages (task 0.5b, the runner contract for app.install in itcc/tools/README.md): when a job's params carry
// package_file and sha256 (with item_id), the runner fetches GET /agent/v1/packages/<item_id> into
// <data>\packages\<item_id>\<package_file> before the script runs, and passes the full path as params.package_path. The
// sha256 is checked three ways and all must agree: the signed manifest's packages entry, the job's sha256 param and the
// server's X-ITCC-Sha256 header (a difference = package_hash, nothing runs); the manifest's size is the most that is
// accepted. A file already there with the right hash is used again without a download (cached by hash); a broken download
// resumes with Range. The folder is SYSTEM + Administrators only (Windows, elevated).
// Phase 2, the second package (README "The ITCC mirror"): params with mirror_item_id + mirror_file + mirror_sha256 (the
// server's mirror of a Microsoft download, e.g. ODT's setup.exe for app.install_m365 v2) are fetched the same way from
// GET /agent/v1/packages/<mirror_item_id> and passed as params.mirror_path. A mirror the signed manifest does not list (as the
// job names it) = mirror_not_downloaded; a hash that differs = package_hash, as for the first package.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Itcc.Agent.Tools;

/// <summary>
/// Where a job's params name a package and where the runner puts its path: the job's one package (item_id, package_file,
/// sha256 → package_path) or its second package, the ITCC mirror (mirror_item_id, mirror_file, mirror_sha256 → mirror_path).
/// <paramref name="NotListedCode"/> is the error code when the signed manifest does not list it as the job names it.
/// </summary>
public sealed record PackageSlot(string Label, string ItemParam, string FileParam, string ShaParam, string PathParam, string NotListedCode)
{
    public static readonly PackageSlot Main = new("package", "item_id", "package_file", "sha256", "package_path", "package_not_in_manifest");
    public static readonly PackageSlot Mirror = new("mirror", "mirror_item_id", "mirror_file", "mirror_sha256", "mirror_path", "mirror_not_downloaded");
    public static readonly IReadOnlyList<PackageSlot> All = [Main, Mirror];
}

/// <summary>A package a job needs, as the signed manifest and the job agree on it, and the param that gets its path.</summary>
public sealed record PackageNeed(string ItemId, string FileName, string Sha256, long Size, string PathParam = PackageStore.PathParam);

public sealed partial class PackageStore(string packagesDirectory, ResumableDownloader downloader)
{
    public const string PathParam = "package_path";
    public const string MirrorPathParam = "mirror_path";

    [GeneratedRegex("^[1-9][0-9]{0,11}$")]
    private static partial Regex ItemId();

    // The server's FILE_NAME (modules/catalogue): starts with a letter or digit, so never "." or "..".
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$")]
    private static partial Regex FileName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    public string Directory { get; } = packagesDirectory;

    public string PathOf(PackageNeed need) => Path.Combine(Directory, need.ItemId, need.FileName);

    /// <summary>
    /// The packages the (already schema-checked) params ask for, in slot order (the job's package, then the mirror): empty =
    /// none; each checked against the signed manifest; an error ("code: detail") = the job must not run.
    /// </summary>
    public static (IReadOnlyList<PackageNeed> Needs, string? Error) Check(JsonObject parameters, ManifestStore manifests)
    {
        foreach (var slot in PackageSlot.All)
            if (parameters.ContainsKey(slot.PathParam)) return ([], $"bad_params: {slot.PathParam} is set by the agent, never by the job");
        var needs = new List<PackageNeed>();
        foreach (var slot in PackageSlot.All)
        {
            var (need, error) = CheckSlot(slot, parameters, manifests);
            if (error is not null) return ([], error);
            if (need is not null) needs.Add(need);
        }
        return (needs, null);
    }

    private static (PackageNeed? Need, string? Error) CheckSlot(PackageSlot slot, JsonObject parameters, ManifestStore manifests)
    {
        var file = Str(parameters[slot.FileParam]);
        var sha = Str(parameters[slot.ShaParam]);
        // The id alone is an ordinary parameter (an app.* item without a file; teams.provision_new v2's mirror_item_id, whose file
        // comes in the job's one package): a package only when the file and its hash are named.
        if (file is null && sha is null) return (null, null);
        if (file is null || sha is null) return (null, $"bad_params: {slot.FileParam} and {slot.ShaParam} go together");
        var item = Str(parameters[slot.ItemParam]);
        if (item is null || !ItemId().IsMatch(item))
            return (null, slot == PackageSlot.Main ? "bad_params: a package job needs item_id (a catalogue item id)" : $"bad_params: a mirrored file needs {slot.ItemParam} (a catalogue item id)");
        if (!FileName().IsMatch(file)) return (null, $"bad_params: {slot.FileParam} is not a plain file name");
        if (!Sha256Hex().IsMatch(sha)) return (null, $"bad_params: {slot.ShaParam} must be 64 lower-case hex characters");
        var (entry, error) = manifests.FindPackage(item);
        var what = slot == PackageSlot.Main ? "" : "the ITCC mirror the job names: ";
        if (entry is null) return (null, $"{slot.NotListedCode}: {what}{error}");
        if (entry.Sha256 != sha)
            return (null, $"package_hash: the job's {slot.ShaParam} {sha} is not the signed manifest's {entry.Sha256 ?? "(none)"} for item {item}");
        if (entry.Filename != file)
            return (null, $"{slot.NotListedCode}: {what}the job's {slot.FileParam} {file} is not the signed manifest's {entry.Filename ?? "(none)"} for item {item}");
        if (entry.Size is not { } size || size < 0) return (null, $"{slot.NotListedCode}: {what}the signed manifest gives no size for item {item}");
        return (new PackageNeed(item, file, sha, size, slot.PathParam), null);
    }

    /// <summary>The package in its place (downloaded unless cached), or why not.</summary>
    public async Task<DownloadOutcome> EnsureAsync(PackageNeed need, Func<int, Task<bool>>? milestone, CancellationToken ct, bool allowDownload = true)
    {
        var folder = Path.Combine(Directory, need.ItemId);
        System.IO.Directory.CreateDirectory(folder);
        FolderAcl.RestrictToSystemAndAdmins(folder);
        var spec = new DownloadSpec($"/agent/v1/packages/{need.ItemId}", PathOf(need), need.Sha256, need.Size, "package_hash", "package_too_large",
            $"package {need.FileName} (item {need.ItemId})");
        return await downloader.GetAsync(spec, milestone, ct, allowDownload);
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
