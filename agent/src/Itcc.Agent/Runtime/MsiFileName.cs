// Reads the server and the one-time enrolment code from the installer's file name, so a PC can be enrolled by double-clicking the
// MSI that ITCC's "Add PC" download link gives (GET /setup/<code> names it ITCC-Setup-<version>_<host>_<CODE>.msi).
using System.Text.RegularExpressions;

namespace Itcc.Agent.Runtime;

public static partial class MsiFileName
{
    /// <summary>The server's https origin and the code in an installer file name, or null when the name carries none (a plain
    /// ITCC-Setup-0.4.0.msi). Tolerates what browsers and Windows add to a downloaded name: " (1)" before .msi for a second
    /// copy, spaces instead of underscores, any letter case. The code is given back as XXXX-XXXX, upper case.</summary>
    public static (string Server, string Code)? Parse(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var name = path.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var m = Pattern().Match(name);
        if (!m.Success) return null;
        var host = m.Groups["host"].Value.ToLowerInvariant();
        var code = m.Groups["code"].Value.ToUpperInvariant().Replace("-", "", StringComparison.Ordinal);
        return ($"https://{host}", $"{code[..4]}-{code[4..]}");
    }

    // ITCC-Setup-<version>_<host>_<code>[ (n)].msi; a host is labels of letters, digits and hyphens with at least one dot; the code
    // uses ITCC's 32 letters (no 0/O, 1/I), with or without its hyphen.
    [GeneratedRegex(@"^ITCC-Setup-[0-9][0-9A-Za-z.\-]*[_ ]+(?<host>[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]*[A-Za-z0-9])?)+)[_ ]+(?<code>[A-HJ-NP-Za-hj-np-z2-9]{4}-?[A-HJ-NP-Za-hj-np-z2-9]{4})(?: ?\(\d{1,3}\))?\.msi$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
