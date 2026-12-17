// Compares version text the way installers write it: "10.0.26100.1", "4.2", "25.00", "24.08", "v1.2". Each dot-separated
// part is compared as a number (so 24.10 > 24.08 and 25.00 == 25), missing parts count as 0. A part that does not start
// with a digit cannot be compared ("Unknown", "beta"): the comparison is then "not comparable", never a guess.
using System.Globalization;

namespace Itcc.Agent.Tools.Verification;

public static class VersionCompare
{
    public static readonly IReadOnlyList<string> Operators = [">=", "==", "<="];

    /// <summary>The numeric parts, or null when the text is not a comparable version.</summary>
    public static long[]? Parse(string? text)
    {
        if (text is null) return null;
        var t = text.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        if (t.Length == 0) return null;
        var parts = t.Split('.');
        if (parts.Length > 8) return null;
        var numbers = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            var digits = 0;
            while (digits < p.Length && char.IsAsciiDigit(p[digits])) digits++;
            if (digits == 0 || digits > 18) return null;
            numbers[i] = long.Parse(p.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture);
        }
        return numbers;
    }

    /// <summary>-1, 0 or 1; null when either side is not a comparable version.</summary>
    public static int? Compare(string? a, string? b)
    {
        var x = Parse(a);
        var y = Parse(b);
        if (x is null || y is null) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var l = i < x.Length ? x[i] : 0;
            var r = i < y.Length ? y[i] : 0;
            if (l != r) return l < r ? -1 : 1;
        }
        return 0;
    }

    /// <summary>Whether <paramref name="actual"/> op <paramref name="wanted"/> holds; null when not comparable or the operator is unknown.</summary>
    public static bool? Satisfies(string? actual, string? op, string? wanted)
    {
        if (op is null || !Operators.Contains(op)) return null;
        var c = Compare(actual, wanted);
        if (c is null) return null;
        return op switch { ">=" => c >= 0, "<=" => c <= 0, _ => c == 0 };
    }
}
