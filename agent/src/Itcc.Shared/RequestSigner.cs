// Signs every agent request the way the server checks it (itcc/server/core/devsig.js):
//   ITCC-Device: <device_id>;ts=<unix>;nonce=<base64url>;sig=<base64>   over   METHOD\nPATH\nsha256hex(body)\nts\nnonce
// ECDSA P-256 with SHA-256, signature in IEEE P1363 form (64 bytes r||s). PATH is the path only, never the query string.
using System.Security.Cryptography;
using System.Text;

namespace Itcc.Shared;

public sealed record SignedHeader(string Value, long Ts, string Nonce, string Signature);

public static class RequestSigner
{
    public const string HeaderName = "ITCC-Device";

    /// <summary>The exact bytes that are signed.</summary>
    public static byte[] Message(string method, string path, ReadOnlySpan<byte> body, long ts, string nonce)
    {
        var text = $"{method.ToUpperInvariant()}\n{PathOnly(path)}\n{Sha256.Hex(body)}\n{ts}\n{nonce}";
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>Path without query string or fragment, as the server's pathOnly() does.</summary>
    public static string PathOnly(string path)
    {
        var p = string.IsNullOrEmpty(path) ? "/" : path;
        var q = p.IndexOfAny(['?', '#']);
        return q >= 0 ? p[..q] : p;
    }

    /// <summary>16 random bytes, base64url without padding (22 characters).</summary>
    public static string NewNonce()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url(bytes);
    }

    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static SignedHeader Sign(ECDsa key, long deviceId, string method, string path, ReadOnlySpan<byte> body, long ts, string? nonce = null)
    {
        if (key.KeySize != 256) throw new ArgumentException("The device key must be ECDSA P-256", nameof(key));
        nonce ??= NewNonce();
        var sig = key.SignData(Message(method, path, body, ts, nonce), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = Convert.ToBase64String(sig);
        return new SignedHeader($"{deviceId};ts={ts};nonce={nonce};sig={sigB64}", ts, nonce, sigB64);
    }

    /// <summary>Checks a header the way the server does (used by tests and the fake server).</summary>
    public static bool Verify(ECDsa publicKey, string header, string method, string path, ReadOnlySpan<byte> body, out long deviceId, out long ts, out string nonce)
    {
        deviceId = 0; ts = 0; nonce = "";
        var parts = header.Split(';');
        if (parts.Length != 4 || !long.TryParse(parts[0], out deviceId)) return false;
        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(1))
        {
            var i = part.IndexOf('=');
            if (i <= 0) return false;
            kv[part[..i].Trim()] = part[(i + 1)..].Trim();
        }
        if (!kv.TryGetValue("ts", out var tsText) || !long.TryParse(tsText, out ts)) return false;
        if (!kv.TryGetValue("nonce", out nonce!) || nonce.Length is < 16 or > 64) return false;
        if (!kv.TryGetValue("sig", out var sigText) || sigText.Length != 88) return false;
        byte[] sig;
        try { sig = Convert.FromBase64String(sigText); } catch (FormatException) { return false; }
        return publicKey.VerifyData(Message(method, path, body, ts, nonce), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
