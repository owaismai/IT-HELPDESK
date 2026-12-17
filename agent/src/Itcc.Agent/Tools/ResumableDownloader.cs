// Downloads one file from a signed agent route (packages, agent builds) into its place on the PC, never trusting what it
// has not hashed: an existing file whose sha256 is the expected one is used as it is (cached by hash); otherwise the body
// is streamed into "<name>.part" next to it, resumed with Range from what the .part already holds after a broken
// connection (up to MaxAttempts tries with backoff), refused when the server's X-ITCC-Sha256 differs or it sends more than
// the expected size, hashed when complete and only then renamed over the final name (a crash leaves the old file or the
// .part, never a half file under the real name). A wrong hash deletes the .part, so the next try starts clean.
using Itcc.Agent.Api;
using Itcc.Shared;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Tools;

/// <summary>
/// One file to fetch. <paramref name="HashError"/> / <paramref name="SizeError"/> are the error codes a wrong hash or size gives
/// (packages say package_hash / package_too_large, agent builds sha256_mismatch / too_large).
/// </summary>
public sealed record DownloadSpec(string UrlPath, string FinalPath, string ExpectedSha256, long ExpectedSize, string HashError, string SizeError, string What);

/// <summary>Ok (with the path) or Error ("code: detail"); FromCache = nothing was downloaded; LeaseLost = a progress post got 409.</summary>
public sealed record DownloadOutcome(bool Ok, string? Error, bool FromCache, long Downloaded, bool LeaseLost = false)
{
    public static DownloadOutcome Fail(string error, long downloaded = 0, bool leaseLost = false) => new(false, error, false, downloaded, leaseLost);
}

/// <summary>Thrown from a progress callback to stop a download (the server moved the job on).</summary>
public sealed class DownloadStoppedException(string message) : Exception(message);

public sealed class ResumableDownloader(ApiClient api, Func<TimeSpan, CancellationToken, Task> delay, ILogger logger)
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Progress milestones (25/50/75 %) are reported only for files larger than this.</summary>
    public long MilestonesAbove { get; init; } = 50L * 1024 * 1024;

    public static string PartPathOf(string finalPath) =>
        Path.Combine(Path.GetDirectoryName(finalPath)!, "." + Path.GetFileName(finalPath) + ".part");

    /// <param name="milestone">Called once at 25, 50 and 75 % of a file larger than <see cref="MilestonesAbove"/>; false = stop (lease lost).</param>
    public async Task<DownloadOutcome> GetAsync(DownloadSpec spec, Func<int, Task<bool>>? milestone, CancellationToken ct, bool allowDownload = true)
    {
        var expected = spec.ExpectedSha256.ToLowerInvariant();
        if (spec.ExpectedSize < 0) return DownloadOutcome.Fail($"{spec.SizeError}: {spec.What} has no size in the signed manifest");
        if (File.Exists(spec.FinalPath))
        {
            if (new FileInfo(spec.FinalPath).Length == spec.ExpectedSize && await HashFileAsync(spec.FinalPath, ct) == expected)
                return new DownloadOutcome(true, null, true, 0);
            logger.LogWarning("Stored {What} does not match the signed sha256; fetching it again", spec.What);
        }
        if (!allowDownload) return DownloadOutcome.Fail($"not_downloaded: {spec.What} is not stored on this PC");

        Directory.CreateDirectory(Path.GetDirectoryName(spec.FinalPath)!);
        var part = PartPathOf(spec.FinalPath);
        // One tracker for the whole download, across every Range resume and restart: each milestone is reported at most once.
        var marks = new DownloadMilestones(spec.ExpectedSize > MilestonesAbove && milestone is not null);
        long downloaded = 0;
        string? lastError = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have > spec.ExpectedSize)
            {
                File.Delete(part);
                have = 0;
            }
            if (have < spec.ExpectedSize || spec.ExpectedSize == 0 && !File.Exists(part))
            {
                var (result, error, stop) = await FetchAsync(spec, part, have, marks, milestone, ct);
                downloaded += result?.Written ?? 0;
                if (stop is not null) return stop with { Downloaded = downloaded };
                if (error is not null)
                {
                    lastError = error;
                    if (attempt < MaxAttempts)
                    {
                        var wait = Backoff.Delay(attempt, Random.Shared);
                        logger.LogWarning("Download of {What} broke ({Error}); resuming in {Seconds:0} s", spec.What, error, wait.TotalSeconds);
                        await delay(wait, ct);
                    }
                    continue;
                }
                have = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (have < spec.ExpectedSize)
                {
                    lastError = $"the server's answer ended after {have} of {spec.ExpectedSize} bytes";
                    continue;
                }
            }
            if (have > spec.ExpectedSize)
            {
                File.Delete(part);
                return DownloadOutcome.Fail($"{spec.SizeError}: {spec.What} is larger than the {spec.ExpectedSize} bytes the signed manifest says", downloaded);
            }
            var actual = await HashFileAsync(part, ct);
            if (actual != expected)
            {
                File.Delete(part);
                return DownloadOutcome.Fail($"{spec.HashError}: the downloaded {spec.What} has sha256 {actual}, the signed manifest says {expected}", downloaded);
            }
            File.Move(part, spec.FinalPath, overwrite: true);
            logger.LogInformation("Stored {What} ({Bytes} bytes, sha256 {Sha})", spec.What, spec.ExpectedSize, expected[..12]);
            return new DownloadOutcome(true, null, false, downloaded);
        }
        return DownloadOutcome.Fail($"download_failed: {spec.What}: {lastError ?? "no answer"} (after {MaxAttempts} tries)", downloaded);
    }

    /// <summary>One request from byte <paramref name="from"/>. Error = worth another try; Stop = final (wrong hash, too large, 4xx, lease lost).</summary>
    private async Task<(ApiResult? Result, string? Error, DownloadOutcome? Stop)> FetchAsync(DownloadSpec spec, string part, long from,
        DownloadMilestones marks, Func<int, Task<bool>>? milestone, CancellationToken ct)
    {
        FileStream? file = null;
        string? refusal = null;
        var start = from;
        var expected = spec.ExpectedSha256.ToLowerInvariant();
        DownloadTarget target = null!;
        target = new DownloadTarget
        {
            StallTimeout = StallTimeout,
            Open = h =>
            {
                if (h.Sha256Header is { } header && header.Trim().ToLowerInvariant() != expected)
                {
                    refusal = $"{spec.HashError}: the server's X-ITCC-Sha256 header {header} differs from the signed manifest's {expected}";
                    return null;
                }
                if (h.TotalLength is { } total && total != spec.ExpectedSize)
                {
                    refusal = total > spec.ExpectedSize
                        ? $"{spec.SizeError}: the server says {spec.What} is {total} bytes, the signed manifest {spec.ExpectedSize}"
                        : $"{spec.HashError}: the server says {spec.What} is {total} bytes, the signed manifest {spec.ExpectedSize}";
                    return null;
                }
                // 206 from where we asked = append; anything else (200, or a range we did not ask for) = start again.
                var resume = h.Status == 206 && h.RangeStart == from && from > 0;
                var room = resume ? spec.ExpectedSize - from : spec.ExpectedSize;
                if (h.Status != 206 && h.ContentLength is { } length && length != room)
                {
                    refusal = length > room
                        ? $"{spec.SizeError}: the server sends {length} bytes for {spec.What}, the signed manifest says {spec.ExpectedSize}"
                        : $"{spec.HashError}: the server sends {length} bytes for {spec.What}, the signed manifest says {spec.ExpectedSize}";
                    return null;
                }
                target.MaxBytes = room;                              // one byte more = too large, reading stops there
                start = resume ? from : 0;
                file = new FileStream(part, resume ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                return file;
            },
            Written = async n =>
            {
                if (milestone is null) return;
                foreach (var mark in marks.Reached(start + n, spec.ExpectedSize))
                {
                    if (!await milestone(mark)) throw new DownloadStoppedException("the server moved the job on during the download");
                }
            },
        };
        try
        {
            ApiResult r;
            try
            {
                r = await api.DownloadAsync(spec.UrlPath, from, target, ct);
            }
            finally
            {
                if (file is not null) await file.DisposeAsync();
            }
            if (refusal is not null)
            {
                if (File.Exists(part)) File.Delete(part);
                return (r, null, DownloadOutcome.Fail(refusal));
            }
            if (r.TooLarge)
            {
                File.Delete(part);
                return (r, null, DownloadOutcome.Fail($"{spec.SizeError}: the server sent more than the {spec.ExpectedSize} bytes the signed manifest says for {spec.What}"));
            }
            if (r.Status == 416)
            {
                if (File.Exists(part)) File.Delete(part);           // our .part is not a prefix the server knows: start again
                return (r, "416 range not satisfiable", null);
            }
            if (!r.IsSuccess)
                return (r, null, DownloadOutcome.Fail($"download_failed: the server answered {r.Status} {r.Error?.Code}".TrimEnd() + $" for {spec.What}"));
            return (r, null, null);
        }
        catch (DownloadStoppedException e)
        {
            return (null, null, DownloadOutcome.Fail($"lease_lost: {e.Message}", leaseLost: true));
        }
        catch (ServerUnavailableException e)
        {
            return (null, e.Message, null);
        }
        catch (ApiException e) when (e is not DeviceRetiredException)
        {
            return (null, null, DownloadOutcome.Fail($"download_failed: {e.Message}"));
        }
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
    }
}

/// <summary>
/// The 25 / 50 / 75 % milestones of one download. It remembers the last one reported, so each is reported at most once per
/// download: a Range resume, a restart from byte 0 (the server answered 200 to a Range request, or the .part was dropped) or a
/// read that crosses several marks at once never reports a mark again, and marks are reported in rising order.
/// </summary>
public sealed class DownloadMilestones(bool enabled)
{
    public static readonly int[] Marks = [25, 50, 75];

    /// <summary>The highest milestone reported so far (0 = none).</summary>
    public int LastReported { get; private set; }

    /// <summary>The milestones newly passed with <paramref name="done"/> of <paramref name="total"/> bytes; each is then counted as reported.</summary>
    public IReadOnlyList<int> Reached(long done, long total)
    {
        if (!enabled || total <= 0) return [];
        var percent = done >= total ? 100 : (int)(done * 100 / total);
        List<int>? due = null;
        foreach (var mark in Marks)
        {
            if (mark <= LastReported || mark > percent) continue;
            (due ??= []).Add(mark);
        }
        if (due is null) return [];
        LastReported = due[^1];
        return due;
    }
}
