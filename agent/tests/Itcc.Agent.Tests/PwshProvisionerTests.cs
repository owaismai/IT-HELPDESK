// The agent fetches ITCC's PowerShell 7 and the WinGet module when the install did not bundle them (10 Dec 2026): the pins equal
// installer/modules/VERSIONS.json, a file with the wrong sha256 is never unpacked, the nupkg's packaging files are removed, and a
// PC that already has both downloads nothing.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Itcc.Agent.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Itcc.Agent.Tests;

public class PwshProvisionerTests
{
    private static string Dir()
    {
        var d = Path.Combine(Path.GetTempPath(), "itcc-pwshp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static byte[] Zip(params string[] names)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var n in names) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write("x " + n); }
        return ms.ToArray();
    }

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    [Fact]
    public void Pins_equal_versions_json()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "installer", "modules", "VERSIONS.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var ps = doc.RootElement.GetProperty("PowerShell");
        var wg = doc.RootElement.GetProperty("Microsoft.WinGet.Client");
        Assert.Equal(RuntimePins.PwshVersion, ps.GetProperty("version").GetString());
        Assert.Equal(RuntimePins.PwshUrl, ps.GetProperty("url").GetString());
        Assert.Equal(RuntimePins.PwshSha256, ps.GetProperty("zip_sha256").GetString());
        Assert.Equal(RuntimePins.WinGetVersion, wg.GetProperty("version").GetString());
        Assert.Equal(RuntimePins.WinGetUrl, wg.GetProperty("url").GetString());
        Assert.Equal(RuntimePins.WinGetSha256, wg.GetProperty("nupkg_sha256").GetString());
    }

    [Fact]
    public async Task Fetches_both_checks_hashes_and_tidies_the_nupkg()
    {
        var root = Dir();
        var pwsh = Zip("pwsh.exe", "pwsh.dll", "System.Management.Automation.dll", "hostfxr.dll", "Modules/x.psm1");
        var nupkg = Zip("Microsoft.WinGet.Client.psd1", "Microsoft.WinGet.Client.nuspec", "[Content_Types].xml", "_rels/.rels", "package/services/x.psmdcp");
        var asked = new List<string>();
        Task Download(string url, string file, CancellationToken _)
        {
            asked.Add(url);
            File.WriteAllBytes(file, url == "p" ? pwsh : nupkg);
            return Task.CompletedTask;
        }
        var p = new PwshProvisioner(Path.Combine(root, "ITCC"), Path.Combine(root, "tmp"), Download, NullLogger.Instance, ("p", Sha(pwsh)), ("w", Sha(nupkg)));
        Assert.True(await p.EnsureAsync(CancellationToken.None));
        Assert.Equal(["p", "w"], asked);
        Assert.True(File.Exists(Path.Combine(p.PwshHome, "Modules", "x.psm1")));
        Assert.True(File.Exists(Path.Combine(p.ModuleDir, "Microsoft.WinGet.Client.psd1")));
        foreach (var meta in new[] { "Microsoft.WinGet.Client.nuspec", "[Content_Types].xml", "_rels", "package" })
            Assert.False(Path.Exists(Path.Combine(p.ModuleDir, meta)));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "tmp")));

        asked.Clear();                                   // both present: nothing is downloaded again
        Assert.True(await p.EnsureAsync(CancellationToken.None));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task A_wrong_hash_is_never_unpacked()
    {
        var root = Dir();
        var p = new PwshProvisioner(Path.Combine(root, "ITCC"), Path.Combine(root, "tmp"),
            (url, file, _) => { File.WriteAllBytes(file, Zip("pwsh.exe")); return Task.CompletedTask; }, NullLogger.Instance,
            ("p", new string('0', 64)), ("w", new string('0', 64)));
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => p.EnsureAsync(CancellationToken.None));
        Assert.Contains("not unpacked", e.Message);
        Assert.False(Directory.Exists(p.PwshHome));
        Assert.False(p.PwshPresent);
    }

    [Fact]
    public async Task A_zip_without_powershell_is_refused()
    {
        var root = Dir();
        var bad = Zip("readme.txt");
        var p = new PwshProvisioner(Path.Combine(root, "ITCC"), Path.Combine(root, "tmp"),
            (url, file, _) => { File.WriteAllBytes(file, bad); return Task.CompletedTask; }, NullLogger.Instance, ("p", Sha(bad)), ("w", Sha(bad)));
        await Assert.ThrowsAsync<InvalidDataException>(() => p.EnsureAsync(CancellationToken.None));
    }
}
