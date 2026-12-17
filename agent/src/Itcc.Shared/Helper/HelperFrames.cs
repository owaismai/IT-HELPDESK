// The frame codec of the pipe between itcc-agent.exe (SYSTEM) and itcc-helper.exe (the signed-in user): each frame is a
// 4-byte little-endian length followed by that many bytes of UTF-8 JSON, one JSON object per frame, at most 1 MB.
// Anything else (length 0 or above the limit, a pipe that ends inside a frame, text that is not UTF-8 JSON, JSON that is
// not an object, nesting deeper than 16) is a HelperProtocolException, and whoever reads it closes the pipe.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Itcc.Shared.Helper;

/// <summary>The other side broke the pipe protocol; the pipe is closed.</summary>
public sealed class HelperProtocolException(string message) : Exception(message);

public static class HelperFrames
{
    /// <summary>The largest frame body either side accepts or writes (1 MB).</summary>
    public const int MaxFrameBytes = 1024 * 1024;
    public const int MaxDepth = 16;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The frame of <paramref name="message"/>: length prefix + compact JSON. Throws when it is larger than the limit.</summary>
    public static byte[] Encode(JsonObject message, int maxBytes = MaxFrameBytes)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString(HelperJson.WireOptions));
        if (body.Length == 0 || body.Length > maxBytes) throw new HelperProtocolException($"a frame of {body.Length} bytes is outside 1..{maxBytes}");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }

    public static async Task WriteAsync(Stream stream, JsonObject message, CancellationToken ct, int maxBytes = MaxFrameBytes)
    {
        var frame = Encode(message, maxBytes);
        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>The next frame's JSON object, or null when the pipe ended cleanly between frames.</summary>
    public static async Task<JsonObject?> ReadAsync(Stream stream, CancellationToken ct, int maxBytes = MaxFrameBytes)
    {
        var prefix = new byte[4];
        var got = await FillAsync(stream, prefix, ct);
        if (got == 0) return null;
        if (got < 4) throw new HelperProtocolException("the pipe ended inside a frame's length");
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > maxBytes) throw new HelperProtocolException($"a frame of {length} bytes is outside 1..{maxBytes}");
        var body = new byte[length];
        if (await FillAsync(stream, body, ct) < length) throw new HelperProtocolException("the pipe ended inside a frame");
        return Decode(body);
    }

    /// <summary>A frame body as a JSON object; HelperProtocolException when it is not one.</summary>
    public static JsonObject Decode(ReadOnlySpan<byte> body)
    {
        string text;
        try { text = StrictUtf8.GetString(body); }
        catch (DecoderFallbackException) { throw new HelperProtocolException("the frame is not UTF-8 text"); }
        try
        {
            var node = JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = false }, new JsonDocumentOptions { MaxDepth = MaxDepth });
            if (node is not JsonObject o) throw new HelperProtocolException("the frame is not a JSON object");
            _ = o.Count;                             // materialise now: a duplicate key throws here
            return o;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new HelperProtocolException($"the frame is not valid JSON: {e.Message}");
        }
    }

    private static async Task<int> FillAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
