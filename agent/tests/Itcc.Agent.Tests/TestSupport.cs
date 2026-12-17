// Shared test helpers: a temporary folder, a fake PC identity, a delay that records instead of sleeping, the Node test
// vectors, and DevsigCheck, an independent C# copy of the server's devsig.verifyRequest (so the agent's signer is
// checked against the server's rules, not against itself).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Itcc.Agent.Inventory;

namespace Itcc.Agent.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "itcc-agent-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public sealed class FakeIdentity : IMachineIdentity
{
    public string Hostname { get; init; } = "PC-TEST-01";
    public string BiosSerial { get; init; } = "TESTSERIAL123";
    public IReadOnlyList<string> Macs { get; init; } = ["AA:BB:CC:DD:EE:01"];
    public string OsEdition { get; init; } = "Test Windows 11 Pro";
    public string OsBuild { get; init; } = "26100.1";
}

/// <summary>A delay that returns at once and remembers what it was asked to wait.</summary>
public sealed class RecordingDelay
{
    public List<TimeSpan> Waits { get; } = [];
    public Task Delay(TimeSpan wait, CancellationToken ct)
    {
        lock (Waits) Waits.Add(wait);
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

public static class Vectors
{
    private static readonly Lazy<JsonObject> Data = new(() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", "node_vectors.json")))!.AsObject());
    public static JsonObject All => Data.Value;
}

/// <summary>devsig.js verifyRequest, rewritten from the JavaScript (header regexes, message, P1363), without the database.</summary>
public static partial class DevsigCheck
{
    [GeneratedRegex("^\\d{1,12}$")] private static partial Regex Digits();
    [GeneratedRegex("^[A-Za-z0-9_-]{16,64}$")] private static partial Regex Nonce();
    [GeneratedRegex("^[A-Za-z0-9+/]{86}==$")] private static partial Regex Sig();

    public sealed record Parsed(long DeviceId, long Ts, string Nonce, byte[] Sig);

    public static Parsed? ParseHeader(string? value)
    {
        var parts = (value ?? "").Split(';');
        if (parts.Length != 4 || !Digits().IsMatch(parts[0])) return null;
        var kv = new Dictionary<string, string>();
        foreach (var p in parts.Skip(1))
        {
            var i = p.IndexOf('=');
            if (i <= 0) return null;
            kv[p[..i].Trim()] = p[(i + 1)..].Trim();
        }
        if (!Digits().IsMatch(kv.GetValueOrDefault("ts", "")) || !Nonce().IsMatch(kv.GetValueOrDefault("nonce", "")) || !Sig().IsMatch(kv.GetValueOrDefault("sig", ""))) return null;
        return new Parsed(long.Parse(parts[0]), long.Parse(kv["ts"]), kv["nonce"], Convert.FromBase64String(kv["sig"]));
    }

    public static byte[] Message(string method, string path, byte[] body, long ts, string nonce)
    {
        var pathOnly = path.Split('?')[0].Split('#')[0];
        var hash = Convert.ToHexStringLower(SHA256.HashData(body));
        return Encoding.UTF8.GetBytes($"{method.ToUpperInvariant()}\n{pathOnly}\n{hash}\n{ts}\n{nonce}");
    }

    public static bool Verify(string publicPem, Parsed h, string method, string path, byte[] body)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(publicPem);
        return key.VerifyData(Message(method, path, body, h.Ts, h.Nonce), h.Sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
