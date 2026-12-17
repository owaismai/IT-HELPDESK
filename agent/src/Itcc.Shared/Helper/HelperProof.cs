// The proofs on the agent-helper pipe. On attach the agent sends hello with a fresh 32-byte nonce (base64url); the helper
// answers with HMAC-SHA256 keyed with that nonce over "attached|<sid>|<session_id>", and signs every consent answer the
// same way over "<id>|<answer>|<at>". So an answer can only come from the process that read this pipe's hello: a user
// process cannot forge another session's consent (planning/06 9.2, 03 6.4). HMACs are 64 lowercase hex characters and
// compared in constant time.
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Itcc.Shared.Helper;

public static class HelperProof
{
    public const int NonceBytes = 32;

    /// <summary>A fresh nonce: 32 random bytes, base64url without padding (43 characters).</summary>
    public static string NewNonce() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(NonceBytes));

    public static string Attached(string nonce, string sid, int sessionId) =>
        Mac(nonce, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"attached|{sid}|{sessionId}"));

    public static string ConsentAnswer(string nonce, string id, string answer, string at) => Mac(nonce, $"{id}|{answer}|{at}");

    /// <summary>True when <paramref name="actual"/> is exactly <paramref name="expected"/> (constant time).</summary>
    public static bool Matches(string expected, string? actual) =>
        actual is not null && actual.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));

    private static string Mac(string nonce, string text)
    {
        var key = Base64Url.DecodeFromChars(nonce);
        if (key.Length != NonceBytes) throw new ArgumentException("the nonce must be 32 bytes", nameof(nonce));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
    }
}
