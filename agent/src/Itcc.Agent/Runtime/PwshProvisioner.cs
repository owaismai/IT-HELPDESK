// ITCC's private PowerShell 7 and its Microsoft.WinGet.Client module, fetched by the agent itself (10 Dec 2026, "make the program
// much smaller"): the download a PC installs from (the Mikroserv setup, a self-update) no longer carries the 106 MB PowerShell zip.
// When <ProgramDir>\pwsh\ or <ProgramDir>\modules\Microsoft.WinGet.Client\<v>\ is missing or incomplete, the agent downloads the
// same files installer/modules/VERSIONS.json pins (Microsoft's portable win-x64 zip from the PowerShell GitHub release, the nupkg
// from PSGallery), refuses any file whose sha256 differs from the pin, unpacks into a ".new" folder and swaps it in. Nothing else
// is ever downloaded or run. An install that bundled them (MSI, install.ps1 with pwsh\ in dist) leaves nothing to do. A failure
// is logged and tried again an hour later; meanwhile the pwsh7 tools fail runtime_missing as before.
using System.IO.Compression;
using System.Security.Cryptography;
using Itcc.Shared.Config;
using Itcc.Shared.Tools;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

/// <summary>The pins of installer/modules/VERSIONS.json (a test keeps them equal).</summary>
public static class RuntimePins
{
    public const string PwshVersion = "7.6.6";
    public const string PwshUrl = "https://github.com/PowerShell/PowerShell/releases/download/v7.6.6/PowerShell-7.6.6-win-x64.zip";
    public const string PwshSha256 = "02fe458be20493fbdf43f61ea20610b811ee6c738ab1676c61b9cfcd1a33c860";
    public const string WinGetVersion = "1.29.380";
    public const string WinGetUrl = "https://www.powershellgallery.com/api/v2/package/Microsoft.WinGet.Client/1.29.380";
    public const string WinGetSha256 = "3469e5747eb6b100e51fed3f2057386b5ba60bc8955a6669b5c2eb562e316619";
}

public sealed class PwshProvisioner(string programDir, string tmpDir, Func<string, string, CancellationToken, Task> download, ILogger logger,
    (string Url, string Sha256)? pwshPin = null, (string Url, string Sha256)? winGetPin = null)
{
    private readonly (string Url, string Sha256) _pwsh = pwshPin ?? (RuntimePins.PwshUrl, RuntimePins.PwshSha256);
    private readonly (string Url, string Sha256) _winGet = winGetPin ?? (RuntimePins.WinGetUrl, RuntimePins.WinGetSha256);

    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    private static readonly string[] NupkgMeta = ["_rels", "package", "[Content_Types].xml", "Microsoft.WinGet.Client.nuspec"];

    public string PwshHome => Path.Combine(programDir, Pwsh7Runner.RuntimeFolder);
    public string ModuleDir => Path.Combine(programDir, Pwsh7Runner.ModulesFolder, "Microsoft.WinGet.Client", RuntimePins.WinGetVersion);

    public bool PwshPresent => Pwsh7Runner.RequiredFiles.All(f => File.Exists(Path.Combine(PwshHome, f)));
    public bool ModulePresent => File.Exists(Path.Combine(ModuleDir, "Microsoft.WinGet.Client.psd1"));

    /// <summary>Downloads whatever is missing; true when both are in place afterwards.</summary>
    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        if (!PwshPresent)
        {
            logger.LogInformation("Fetching ITCC's PowerShell {Version} (not bundled with this install)", RuntimePins.PwshVersion);
            await FetchAsync(_pwsh.Url, _pwsh.Sha256, PwshHome, _ => { }, ct);
            if (!PwshPresent) throw new InvalidDataException($"the PowerShell {RuntimePins.PwshVersion} zip did not hold {string.Join(", ", Pwsh7Runner.RequiredFiles)}");
            logger.LogInformation("ITCC's PowerShell {Version} is in {Home}", RuntimePins.PwshVersion, PwshHome);
        }
        if (!ModulePresent)
        {
            logger.LogInformation("Fetching the Microsoft.WinGet.Client {Version} module", RuntimePins.WinGetVersion);
            await FetchAsync(_winGet.Url, _winGet.Sha256, ModuleDir, dir =>
            {
                foreach (var meta in NupkgMeta)
                {
                    var p = Path.Combine(dir, meta);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                    else if (File.Exists(p)) File.Delete(p);
                }
            }, ct);
            if (!ModulePresent) throw new InvalidDataException("the Microsoft.WinGet.Client nupkg had no Microsoft.WinGet.Client.psd1");
            logger.LogInformation("Microsoft.WinGet.Client {Version} is in {Dir}", RuntimePins.WinGetVersion, ModuleDir);
        }
        return PwshPresent && ModulePresent;
    }

    private async Task FetchAsync(string url, string sha256, string target, Action<string> tidy, CancellationToken ct)
    {
        Directory.CreateDirectory(tmpDir);
        var file = Path.Combine(tmpDir, $"runtime-{sha256[..12]}.zip");
        try
        {
            if (!File.Exists(file) || await Sha256Async(file, ct) != sha256)
            {
                File.Delete(file);
                await download(url, file, ct);
            }
            var actual = await Sha256Async(file, ct);
            if (actual != sha256) throw new InvalidDataException($"{url} has sha256 {actual}, the pin is {sha256}: not unpacked");
            var fresh = target + ".new";
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            ZipFile.ExtractToDirectory(file, fresh);
            tidy(fresh);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(fresh, target);
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    private static async Task<string> Sha256Async(string file, CancellationToken ct)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }

    /// <summary>Real downloads: a plain HTTPS GET (system proxy), streamed to the file.</summary>
    public static async Task HttpDownloadAsync(string url, string file, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        await src.CopyToAsync(dst, ct);
    }

    /// <summary>Started once by the agent on an installed Windows PC: keeps trying (hourly) until both are in place.</summary>
    public static void StartInBackground(AgentPaths paths, ILogger logger, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !StartMenuEntry.IsInstalledLayout(paths, AppContext.BaseDirectory)) return;
        var p = new PwshProvisioner(paths.ProgramDir, paths.Tmp, HttpDownloadAsync, logger);
        if (p.PwshPresent && p.ModulePresent) return;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { if (await p.EnsureAsync(ct)) return; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception e) { logger.LogWarning("PowerShell 7 / WinGet module not fetched: {Message} (trying again in an hour)", e.Message); }
                try { await Task.Delay(RetryAfter, ct); } catch (OperationCanceledException) { return; }
            }
        }, ct);
    }
}
