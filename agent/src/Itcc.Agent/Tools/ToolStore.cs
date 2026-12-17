// The agent's copy of each tool script: tools/<name>/<version>/run.ps1 under the data folder. A script is downloaded only
// when the signed manifest lists that exact name, version and sha256; the bytes are hashed before anything is written,
// written atomically, and hashed again every time before use (a cached file that no longer matches is fetched again).
// Names and versions become folder names, so only plain [A-Za-z0-9._-]+ text is accepted (never "." or "..").
using System.Text.RegularExpressions;
using Itcc.Shared;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Tools;

/// <summary>What a download returned: HTTP status, the bytes, the server's X-ITCC-Sha256 header and its error code.</summary>
public sealed record ToolDownload(int Status, byte[] Bytes, string? Sha256Header, string? Error);

public delegate Task<ToolDownload> ToolDownloader(string name, string version, CancellationToken ct);

/// <summary>Where the script is (Ok), or why there is none (Error = code: detail).</summary>
public sealed record ToolFetch(bool Ok, string? ScriptPath, string? Error, bool FromCache)
{
    public static ToolFetch Refused(string error) => new(false, null, error, false);
}

public sealed partial class ToolStore(string toolsDirectory, ToolDownloader download, ILogger logger)
{
    public const string ScriptFileName = "run.ps1";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex PlainName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();

    public string Directory { get; } = toolsDirectory;

    /// <summary>A name or version that is safe as a folder name: [A-Za-z0-9._-]+, at most 100 characters, not only dots.</summary>
    public static bool IsSafeName(string? value) => value is not null && PlainName().IsMatch(value) && value.Trim('.').Length > 0;

    public string FolderOf(string name, string version)
    {
        if (!IsSafeName(name) || !IsSafeName(version)) throw new ArgumentException($"tool name/version '{name}' '{version}' is not plain text");
        return Path.Combine(Directory, name, version);
    }

    public string ScriptPathOf(string name, string version) => Path.Combine(FolderOf(name, version), ScriptFileName);

    /// <summary>
    /// The script for <paramref name="name"/> <paramref name="version"/> whose sha256 must be <paramref name="expectedSha256"/>
    /// (from the signed manifest): the cached copy when it still matches, otherwise downloaded, checked and stored.
    /// </summary>
    public async Task<ToolFetch> EnsureAsync(string name, string version, string? expectedSha256, CancellationToken ct, bool allowDownload = true)
    {
        if (!IsSafeName(name) || !IsSafeName(version)) return ToolFetch.Refused($"unsafe_tool_name: '{Short(name)}' / '{Short(version)}' is not plain [A-Za-z0-9._-] text");
        var expected = expectedSha256?.Trim().ToLowerInvariant();
        if (expected is null || !Sha256Hex().IsMatch(expected)) return ToolFetch.Refused("tool_not_in_manifest: the manifest gives no sha256 for this script");

        var folder = FolderOf(name, version);
        var file = Path.Combine(folder, ScriptFileName);
        if (File.Exists(file))
        {
            var cached = Sha256.Hex(await File.ReadAllBytesAsync(file, ct));
            if (cached == expected) return new ToolFetch(true, file, null, true);
            logger.LogWarning("Cached script {Name} {Version} does not match the manifest (sha256 {Cached}); fetching it again", name, version, cached[..12]);
        }
        if (!allowDownload) return ToolFetch.Refused($"not_downloaded: {name} {version} is not in the local store");

        ToolDownload got;
        try
        {
            got = await download(name, version, ct);
        }
        catch (Exception e) when (e is Api.ServerUnavailableException or Api.ApiException and not Api.DeviceRetiredException)
        {
            return ToolFetch.Refused($"download_failed: {e.Message}");
        }
        if (got.Status != 200) return ToolFetch.Refused($"download_failed: the server answered {got.Status} {got.Error}".TrimEnd());
        var actual = Sha256.Hex(got.Bytes);
        if (actual != expected)
            return ToolFetch.Refused($"sha256_mismatch: the downloaded script has sha256 {actual}, the signed manifest says {expected}");
        if (got.Sha256Header is { } header && header.Trim().ToLowerInvariant() != expected)
            return ToolFetch.Refused($"sha256_mismatch: the server's X-ITCC-Sha256 header {header} differs from the signed manifest");

        System.IO.Directory.CreateDirectory(folder);
        FolderAcl.RestrictToSystemAndAdmins(Path.Combine(Directory, name));
        AtomicFile.WriteAllBytes(file, got.Bytes);
        logger.LogInformation("Stored tool script {Name} {Version} ({Bytes} bytes, sha256 {Sha})", name, version, got.Bytes.Length, expected[..12]);
        return new ToolFetch(true, file, null, false);
    }

    private static string Short(string? s) => s is null ? "(none)" : s.Length > 40 ? s[..40] : s;
}
