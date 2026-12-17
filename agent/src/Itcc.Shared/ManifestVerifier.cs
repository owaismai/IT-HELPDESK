// Checks the server's signed tool manifest before the agent trusts it: ES256 (ECDSA P-256, SHA-256, IEEE P1363) over the
// canonical JSON of the manifest without its "signature" member, with the server key pinned on this PC. Anything else
// (another algorithm, another key id, a changed byte) is refused.
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Itcc.Shared;

public sealed record ManifestCheck(bool Ok, string? Error)
{
    public static readonly ManifestCheck Good = new(true, null);
    public static ManifestCheck Fail(string error) => new(false, error);
}

public sealed class ManifestVerifier : IDisposable
{
    public const string Algorithm = "ES256";
    private readonly ECDsa _key;

    public string KeyId { get; }

    /// <param name="publicKeyPem">The server's public key as SPKI PEM ("BEGIN PUBLIC KEY").</param>
    /// <param name="keyId">The key id the server names for it (GET /agent/v1/signing-key), pinned with the key.</param>
    public ManifestVerifier(string publicKeyPem, string keyId)
    {
        if (string.IsNullOrWhiteSpace(keyId)) throw new ArgumentException("A key id is required", nameof(keyId));
        _key = ECDsa.Create();
        try
        {
            _key.ImportFromPem(publicKeyPem);
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            _key.Dispose();
            throw new ArgumentException("The server signing key is not a PEM public key", nameof(publicKeyPem), e);
        }
        if (_key.KeySize != 256 || _key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
        {
            _key.Dispose();
            throw new ArgumentException("The server signing key must be ECDSA P-256", nameof(publicKeyPem));
        }
        KeyId = keyId;
    }

    /// <summary>The server's key id formula (signer.js keyIdOf): first 16 hex characters of sha256(SPKI DER).</summary>
    public static string KeyIdOf(string publicKeyPem)
    {
        using var k = ECDsa.Create();
        k.ImportFromPem(publicKeyPem);
        return Sha256.Hex(k.ExportSubjectPublicKeyInfo())[..16];
    }

    public ManifestCheck Verify(JsonObject manifest)
    {
        if (manifest["signature"] is not JsonObject signature) return ManifestCheck.Fail("manifest has no signature");
        var alg = signature["alg"] is JsonValue a && a.TryGetValue<string>(out var algText) ? algText : null;
        if (alg != Algorithm) return ManifestCheck.Fail($"manifest signature algorithm '{alg ?? "(none)"}' is not {Algorithm}");
        var keyId = signature["key_id"] is JsonValue k && k.TryGetValue<string>(out var keyIdText) ? keyIdText : null;
        if (keyId != KeyId) return ManifestCheck.Fail($"manifest signed by key '{keyId ?? "(none)"}', pinned key is '{KeyId}'");
        var sigText = signature["sig"] is JsonValue s && s.TryGetValue<string>(out var sigValue) ? sigValue : null;
        if (sigText is null) return ManifestCheck.Fail("manifest signature has no sig");
        byte[] sig;
        try { sig = Convert.FromBase64String(sigText); }
        catch (FormatException) { return ManifestCheck.Fail("manifest sig is not base64"); }
        if (sig.Length != 64) return ManifestCheck.Fail("manifest sig is not a 64-byte P1363 signature");

        var body = new JsonObject();
        foreach (var (name, value) in manifest)
        {
            if (name == "signature") continue;
            body[name] = value?.DeepClone();
        }
        var ok = _key.VerifyData(Canonical.Utf8(body), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return ok ? ManifestCheck.Good : ManifestCheck.Fail("manifest signature does not match its content");
    }

    /// <summary>Signs an object the way the server will (tests and the fake server only; the agent never signs manifests).</summary>
    public static JsonObject SignForTests(JsonObject manifest, ECDsa privateKey, string keyId, string alg = Algorithm)
    {
        var body = new JsonObject();
        foreach (var (name, value) in manifest)
        {
            if (name == "signature") continue;
            body[name] = value?.DeepClone();
        }
        var sig = privateKey.SignData(Canonical.Utf8(body), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signed = (JsonObject)body.DeepClone();
        signed["signature"] = new JsonObject { ["alg"] = alg, ["key_id"] = keyId, ["sig"] = Convert.ToBase64String(sig) };
        return signed;
    }

    public void Dispose() => _key.Dispose();
}
