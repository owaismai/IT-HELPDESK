// SHA-256 helpers: lower-case hex digests of bytes, text and canonical JSON (inventory hashes, request body hashes).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Itcc.Shared;

public static class Sha256
{
    public static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Hex(string text) => Hex(Encoding.UTF8.GetBytes(text));

    /// <summary>sha256 hex of the canonical JSON of a node: the inventory section hash the server compares.</summary>
    public static string OfCanonical(JsonNode? node) => Hex(Canonical.Utf8(node));
}
