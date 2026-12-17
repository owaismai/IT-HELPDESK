// The agent's request signature must be one the server's devsig.verifyRequest accepts: same header shape (its regexes),
// same message, P-256 SHA-256 in 64-byte IEEE P1363 form; and a Node-made signature must check out in C#.
using System.Security.Cryptography;
using System.Text;
using Itcc.Shared;

namespace Itcc.Agent.Tests;

public class RequestSignerTests
{
    [Fact]
    public void Header_is_accepted_by_the_servers_rules()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var body = Encoding.UTF8.GetBytes("{\"status\":{\"uptime_s\":5}}");
        var h = RequestSigner.Sign(key, 17, "post", "/agent/v1/heartbeat?ignored=1", body, 1760000000);

        var parsed = DevsigCheck.ParseHeader(h.Value);
        Assert.NotNull(parsed);
        Assert.Equal(17, parsed.DeviceId);
        Assert.Equal(1760000000, parsed.Ts);
        Assert.Equal(64, parsed.Sig.Length);
        // The server rebuilds the message from the URL path without the query.
        Assert.True(DevsigCheck.Verify(key.ExportSubjectPublicKeyInfoPem(), parsed, "POST", "/agent/v1/heartbeat", body));
        Assert.False(DevsigCheck.Verify(key.ExportSubjectPublicKeyInfoPem(), parsed, "POST", "/agent/v1/heartbeat", Encoding.UTF8.GetBytes("{}")));
        Assert.False(DevsigCheck.Verify(key.ExportSubjectPublicKeyInfoPem(), parsed, "POST", "/agent/v1/inventory", body));
    }

    [Fact]
    public void Message_is_method_path_bodyhash_ts_nonce()
    {
        var m = Encoding.UTF8.GetString(RequestSigner.Message("get", "/agent/v1/jobs/next?wait=25", [], 1760000000, "nonce-nonce-nonce1"));
        Assert.Equal("GET\n/agent/v1/jobs/next\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\n1760000000\nnonce-nonce-nonce1", m);
    }

    [Fact]
    public void Nonce_is_16_random_bytes_base64url_without_padding()
    {
        var a = RequestSigner.NewNonce();
        var b = RequestSigner.NewNonce();
        Assert.Equal(22, a.Length);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Node_signed_request_verifies_in_csharp()
    {
        var v = Vectors.All["signature"]!;
        using var pub = ECDsa.Create();
        pub.ImportFromPem((string)v["device_pubkey_pem"]!);
        var body = Encoding.UTF8.GetBytes((string)v["body"]!);
        Assert.Equal((string)v["message"]!, Encoding.UTF8.GetString(RequestSigner.Message("POST", "/agent/v1/heartbeat", body, 1760000000, "AAAAAAAAAAAAAAAAAAAAAA")));
        Assert.True(RequestSigner.Verify(pub, (string)v["header"]!, "POST", "/agent/v1/heartbeat", body, out var id, out var ts, out var nonce));
        Assert.Equal(42, id);
        Assert.Equal(1760000000, ts);
        Assert.Equal("AAAAAAAAAAAAAAAAAAAAAA", nonce);
        Assert.False(RequestSigner.Verify(pub, (string)v["header"]!, "POST", "/agent/v1/heartbeat", [.. body, (byte)' '], out _, out _, out _));
    }

    [Fact]
    public void Refuses_a_key_that_is_not_p256()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => RequestSigner.Sign(key, 1, "GET", "/x", [], 1));
    }
}
