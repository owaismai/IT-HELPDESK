// Bounded capture of a tool's stdout or stderr: keeps the first half and the last half of the allowed size and notes how
// much was cut in between, so a chatty tool cannot fill the agent's memory and its result line (always last) survives.
// LogText.Fit then cuts stdout + stderr together to the server's 256 KB (UTF-8 bytes) log limit the same way.
using System.Globalization;
using System.Text;

namespace Itcc.Shared.Tools;

public sealed class CappedText
{
    /// <summary>256 K characters per stream (planning/06 9.2: output capped at 256 KB).</summary>
    public const int DefaultMaxChars = 256 * 1024;
    private readonly object _gate = new();
    private readonly int _headMax;
    private readonly StringBuilder _head = new();
    private readonly char[] _ring;
    private int _ringStart;
    private int _ringCount;
    private long _total;

    public CappedText(int maxChars = DefaultMaxChars)
    {
        if (maxChars < 2) throw new ArgumentOutOfRangeException(nameof(maxChars));
        _headMax = maxChars / 2;
        _ring = new char[maxChars - _headMax];
    }

    public long TotalChars { get { lock (_gate) return _total; } }
    public bool Truncated { get { lock (_gate) return _total > _headMax + _ring.Length; } }

    public void Append(ReadOnlySpan<char> chunk)
    {
        lock (_gate)
        {
            _total += chunk.Length;
            var take = Math.Min(_headMax - _head.Length, chunk.Length);
            if (take > 0)
            {
                _head.Append(chunk[..take]);
                chunk = chunk[take..];
            }
            foreach (var c in chunk)
            {
                if (_ringCount < _ring.Length)
                {
                    _ring[(_ringStart + _ringCount) % _ring.Length] = c;
                    _ringCount++;
                }
                else
                {
                    _ring[_ringStart] = c;
                    _ringStart = (_ringStart + 1) % _ring.Length;
                }
            }
        }
    }

    public void Append(string text) => Append(text.AsSpan());

    public override string ToString()
    {
        lock (_gate)
        {
            var tail = new StringBuilder(_ringCount);
            for (var i = 0; i < _ringCount; i++) tail.Append(_ring[(_ringStart + i) % _ring.Length]);
            var kept = _head.Length + _ringCount;
            if (_total <= kept) return _head.ToString() + tail;
            var head = _head.ToString();
            if (head.Length > 0 && char.IsHighSurrogate(head[^1])) head = head[..^1];          // never half a character
            var tailText = tail.ToString();
            if (tailText.Length > 0 && char.IsLowSurrogate(tailText[0])) tailText = tailText[1..];
            return head + LogText.Marker(_total - kept, "characters") + tailText;
        }
    }
}

/// <summary>Fits stdout + stderr into the server's log limit (UTF-8 bytes), keeping the start and the end of each.</summary>
public static class LogText
{
    /// <summary>The server's limit for stdout + stderr of one attempt (itcc/server/modules/jobs LOG_MAX_BYTES).</summary>
    public const int MaxLogBytes = 256 * 1024;

    public static string Marker(long cut, string unit) =>
        string.Create(CultureInfo.InvariantCulture, $"\n[itcc-agent: {cut} {unit} cut here]\n");

    public static (string Stdout, string Stderr, bool Cut) Fit(string stdout, string stderr, int maxBytes = MaxLogBytes)
    {
        var so = Encoding.UTF8.GetByteCount(stdout);
        var se = Encoding.UTF8.GetByteCount(stderr);
        if (so + se <= maxBytes) return (stdout, stderr, false);
        // stderr is usually the short, telling part: it keeps up to a quarter (or all it needs when stdout is small).
        var seBudget = Math.Min(se, Math.Max(maxBytes / 4, maxBytes - so));
        var soBudget = maxBytes - seBudget;
        return (KeepHeadAndTail(stdout, soBudget), KeepHeadAndTail(stderr, seBudget), true);
    }

    /// <summary>The text cut to at most <paramref name="maxBytes"/> UTF-8 bytes: its start, a marker, its end.</summary>
    public static string KeepHeadAndTail(string text, int maxBytes)
    {
        var total = Encoding.UTF8.GetByteCount(text);
        if (total <= maxBytes) return text;
        var markerRoom = Encoding.UTF8.GetByteCount(Marker(total, "bytes"));
        if (maxBytes <= markerRoom) return "";
        var room = maxBytes - markerRoom;
        var headEnd = PrefixLength(text, room / 2);
        var tailStart = SuffixStart(text, room - Encoding.UTF8.GetByteCount(text.AsSpan(0, headEnd)));
        if (tailStart < headEnd) tailStart = headEnd;
        var cut = total - Encoding.UTF8.GetByteCount(text.AsSpan(0, headEnd)) - Encoding.UTF8.GetByteCount(text.AsSpan(tailStart));
        return string.Concat(text.AsSpan(0, headEnd), Marker(cut, "bytes"), text.AsSpan(tailStart));
    }

    /// <summary>How many characters from the start fit into <paramref name="maxBytes"/> UTF-8 bytes (never splitting a pair).</summary>
    public static int PrefixLength(string text, int maxBytes)
    {
        var bytes = 0;
        var i = 0;
        while (i < text.Length)
        {
            var width = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var size = width == 2 ? 4 : Utf8Size(text[i]);
            if (bytes + size > maxBytes) break;
            bytes += size;
            i += width;
        }
        return i;
    }

    /// <summary>The index from which the end of the text fits into <paramref name="maxBytes"/> UTF-8 bytes.</summary>
    public static int SuffixStart(string text, int maxBytes)
    {
        var bytes = 0;
        var i = text.Length;
        while (i > 0)
        {
            var width = char.IsLowSurrogate(text[i - 1]) && i - 2 >= 0 && char.IsHighSurrogate(text[i - 2]) ? 2 : 1;
            var size = width == 2 ? 4 : Utf8Size(text[i - 1]);
            if (bytes + size > maxBytes) break;
            bytes += size;
            i -= width;
        }
        return i;
    }

    private static int Utf8Size(char c) => c < 0x80 ? 1 : c < 0x800 ? 2 : 3;     // a lone surrogate is written as U+FFFD (3 bytes)
}
