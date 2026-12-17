// Canonical JSON: the exact bytes Node's JSON.stringify gives for an object whose keys were sorted at every level.
// The server signs and hashes this form (itcc/server/core/signer.js canonical()), so both sides must agree byte for byte.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Itcc.Shared;

/// <summary>
/// Writes canonical JSON: object keys sorted by UTF-16 code unit (what JavaScript's Array.prototype.sort does), arrays in
/// order, no whitespace, strings escaped exactly like JSON.stringify, numbers formatted exactly like JavaScript's
/// Number.prototype.toString.
/// JavaScript quirk copied on purpose: an object keeps "array index" keys ("0", "9", "10", up to 4294967294) first, in
/// numeric order, whatever order they were inserted in, so Node's output for {"10":1,"9":2,"a":3} is
/// {"9":2,"10":1,"a":3} even after sort(). The agent does the same, or signatures over such objects would not match.
/// Limits (documented, tested): every number is treated as an IEEE double, as JavaScript does, so an integer beyond
/// +-2^53 is written as the nearest double (e.g. 9007199254740993 becomes 9007199254740992), NaN/Infinity cannot occur in
/// parsed JSON and are written as null (like JSON.stringify), -0 is written as 0, and an object with duplicate keys keeps
/// the last value (like JSON.parse). The protocol never relies on numbers beyond 2^53.
/// </summary>
public static class Canonical
{
    public static string Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteNode(sb, node);
        return sb.ToString();
    }

    public static string Serialize(JsonElement element)
    {
        var sb = new StringBuilder();
        WriteElement(sb, element);
        return sb.ToString();
    }

    /// <summary>Canonical JSON of raw JSON text (any valid JSON document).</summary>
    public static string FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Serialize(doc.RootElement);
    }

    public static byte[] Utf8(JsonNode? node) => Encoding.UTF8.GetBytes(Serialize(node));

    private static void WriteNode(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                {
                    var keys = SortKeys(obj.Select(p => p.Key));
                    sb.Append('{');
                    var first = true;
                    foreach (var key in keys)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, key);
                        sb.Append(':');
                        WriteNode(sb, obj[key]);
                    }
                    sb.Append('}');
                    break;
                }
            case JsonArray arr:
                {
                    sb.Append('[');
                    for (var i = 0; i < arr.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        WriteNode(sb, arr[i]);
                    }
                    sb.Append(']');
                    break;
                }
            case JsonValue value:
                // A JsonValue may hold a CLR value (string, long, double, bool, ...) or a JsonElement: round-trip it
                // through JsonElement so both kinds are handled by one set of rules.
                using (var doc = JsonDocument.Parse(value.ToJsonString())) WriteElement(sb, doc.RootElement);
                break;
        }
    }

    private static void WriteElement(StringBuilder sb, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    // Duplicate keys: the last one wins, as in JSON.parse.
                    var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var p in element.EnumerateObject()) props[p.Name] = p.Value;
                    var keys = SortKeys(props.Keys);
                    sb.Append('{');
                    var first = true;
                    foreach (var key in keys)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, key);
                        sb.Append(':');
                        WriteElement(sb, props[key]);
                    }
                    sb.Append('}');
                    break;
                }
            case JsonValueKind.Array:
                {
                    sb.Append('[');
                    var first = true;
                    foreach (var item in element.EnumerateArray())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteElement(sb, item);
                    }
                    sb.Append(']');
                    break;
                }
            case JsonValueKind.String:
                WriteString(sb, element.GetString()!);
                break;
            case JsonValueKind.Number:
                sb.Append(FormatNumber(element.GetDouble()));
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            default:
                sb.Append("null");
                break;
        }
    }

    /// <summary>Key order of a JavaScript object built from sorted keys: array-index keys numerically first, then the rest sorted by UTF-16 code unit.</summary>
    public static List<string> SortKeys(IEnumerable<string> keys)
    {
        var indexes = new List<(uint Index, string Key)>();
        var others = new List<string>();
        foreach (var key in keys)
        {
            if (IsArrayIndex(key, out var n)) indexes.Add((n, key));
            else others.Add(key);
        }
        indexes.Sort((a, b) => a.Index.CompareTo(b.Index));
        others.Sort(string.CompareOrdinal);
        return [.. indexes.Select(i => i.Key), .. others];
    }

    /// <summary>ECMA-262 array index: the canonical decimal form of an integer 0 .. 2^32-2 (no sign, no leading zero).</summary>
    public static bool IsArrayIndex(string key, out uint index)
    {
        index = 0;
        if (key.Length is 0 or > 10 || (key.Length > 1 && key[0] == '0')) return false;
        foreach (var c in key) if (c is < '0' or > '9') return false;
        if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n >= uint.MaxValue) return false;
        index = (uint)n;
        return true;
    }

    /// <summary>A string exactly as JSON.stringify writes it (ES2019 well-formed JSON.stringify).</summary>
    public static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        AppendUnicodeEscape(sb, c);
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(c).Append(s[i + 1]); i++; }
                        else AppendUnicodeEscape(sb, c);     // lone surrogate: escaped, as JSON.stringify does
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        AppendUnicodeEscape(sb, c);
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    private static void AppendUnicodeEscape(StringBuilder sb, char c) =>
        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));

    /// <summary>
    /// A double exactly as JavaScript's Number.prototype.toString writes it (ECMA-262 Number::toString): shortest
    /// round-trip digits, plain notation for exponents -7 &lt; n &lt;= 21, otherwise "1e+21" / "1.5e-7" style.
    /// </summary>
    public static string FormatNumber(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        if (d == 0) return "0";                                   // also -0
        var negative = d < 0;
        // "E16" is not shortest; "R" on .NET Core 3.0+ is the shortest round-trip form. Read its digits and exponent.
        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        string mantissa;
        var exp10 = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            mantissa = r[..e];
            exp10 = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        else
        {
            mantissa = r;
        }
        // digits = significant digits without the point; n = position of the decimal point (ECMA-262's n).
        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fracPart = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var digits = (intPart + fracPart).TrimStart('0');
        var leadingZerosRemoved = (intPart + fracPart).Length - digits.Length;
        var n = intPart.Length - leadingZerosRemoved + exp10;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) return "0";
        var k = digits.Length;

        var sb = new StringBuilder();
        if (negative) sb.Append('-');
        if (k <= n && n <= 21)
        {
            sb.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var exponent = n - 1;
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(exponent >= 0 ? '+' : '-').Append(Math.Abs(exponent).ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
