// The manifest check accepts only an ES256 signature by the pinned key over the canonical JSON without "signature";
// a Node-signed manifest (the server's future signer) must pass, and any tampering, other key or other alg must fail.
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Itcc.Shared;

namespace Itcc.Agent.Tests;

public class ManifestVerifierTests
{
    private static JsonObject Sample() => new()
    {
        ["version"] = 7,
        ["generated_at"] = "2026-10-10T08:00:00Z",
        ["tools"] = new JsonArray(new JsonObject { ["id"] = "fix.spooler_reset", ["version"] = 2, ["sha256"] = new string('a', 64) }),
        ["packages"] = new JsonArray(),
    };

    [Fact]
    public void Accepts_a_manifest_signed_with_the_pinned_key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        var id = ManifestVerifier.KeyIdOf(pem);
        var signed = ManifestVerifier.SignForTests(Sample(), key, id);
        using var v = new ManifestVerifier(pem, id);
        Assert.True(v.Verify(signed).Ok);
        // Key order on the wire does not matter: the check uses canonical JSON.
        var reordered = new JsonObject();
        foreach (var (k, value) in signed.Reverse()) reordered[k] = value?.DeepClone();
        Assert.True(v.Verify(reordered).Ok);
    }

    [Fact]
    public void Refuses_tampering_other_key_other_alg_and_other_key_id()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        var id = ManifestVerifier.KeyIdOf(pem);
        using var v = new ManifestVerifier(pem, id);

        var tampered = ManifestVerifier.SignForTests(Sample(), key, id);
        tampered["tools"]![0]!["version"] = 3;
        Assert.False(v.Verify(tampered).Ok);

        var byOther = ManifestVerifier.SignForTests(Sample(), other, id);
        Assert.Contains("does not match", v.Verify(byOther).Error);

        var ed = ManifestVerifier.SignForTests(Sample(), key, id, alg: "ed25519");
        Assert.Contains("algorithm", v.Verify(ed).Error);

        var wrongId = ManifestVerifier.SignForTests(Sample(), key, "0000000000000000");
        Assert.Contains("pinned key", v.Verify(wrongId).Error);

        Assert.False(v.Verify(Sample()).Ok);                       // no signature at all
        var shortSig = ManifestVerifier.SignForTests(Sample(), key, id);
        shortSig["signature"]!["sig"] = Convert.ToBase64String(new byte[70]);
        Assert.Contains("64-byte", v.Verify(shortSig).Error);
    }

    [Fact]
    public void Accepts_a_manifest_signed_by_node()
    {
        var m = Vectors.All["manifest"]!;
        var pem = (string)m["public_key_pem"]!;
        var keyId = (string)m["key_id"]!;
        Assert.Equal(keyId, ManifestVerifier.KeyIdOf(pem));      // same key id formula as signer.js keyIdOf
        using var v = new ManifestVerifier(pem, keyId);
        var signed = m["signed"]!.AsObject();
        Assert.True(v.Verify(signed).Ok, v.Verify(signed).Error);
        var changed = (JsonObject)signed.DeepClone();
        changed["tools"]![0]!["name"] = "Spooler - reset u";
        Assert.False(v.Verify(changed).Ok);
    }

    [Fact]
    public void Refuses_a_non_p256_pinned_key()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => new ManifestVerifier(p384.ExportSubjectPublicKeyInfoPem(), "x"));
        Assert.Throws<ArgumentException>(() => new ManifestVerifier("not a key", "x"));
    }
}
