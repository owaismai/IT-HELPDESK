// Small helpers for reading WMI (CIM) classes into JSON on Windows: named properties only, snake_case names, WMI dates
// turned into UTC ISO text, and any part that cannot be read returned as "not measured" with the reason.
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Itcc.Agent.Inventory.Windows;

[SupportedOSPlatform("windows")]
internal static class Wmi
{
    public const string Cimv2 = @"root\cimv2";
    public const string Tpm = @"root\cimv2\Security\MicrosoftTpm";
    public const string Defender = @"root\Microsoft\Windows\Defender";
    public const string BitLocker = @"root\cimv2\Security\MicrosoftVolumeEncryption";

    /// <summary>Runs a WQL query and returns one JSON object per instance with the given properties (snake_case).</summary>
    public static List<JsonObject> Query(string scope, string className, string[] properties, string? where = null)
    {
        var wql = $"SELECT {string.Join(", ", properties)} FROM {className}{(where is null ? "" : " WHERE " + where)}";
        var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(30), ReturnImmediately = true, Rewindable = false };
        using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(wql), options);
        using var results = searcher.Get();
        var rows = new List<JsonObject>();
        foreach (var item in results)
        {
            using (item)
            {
                var row = new JsonObject();
                foreach (var name in properties) row[JsonNamingPolicy.SnakeCaseLower.ConvertName(name)] = Value(item, name);
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>The first instance, or null when the class has none.</summary>
    public static JsonObject? First(string scope, string className, string[] properties, string? where = null) =>
        Query(scope, className, properties, where).FirstOrDefault();

    /// <summary>Runs <paramref name="read"/>; if WMI, the registry or access rights fail, returns "not measured" with the reason.</summary>
    public static JsonNode? Try(Func<JsonNode?> read, string what)
    {
        try { return read(); }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        {
            return NotMeasured.Because($"{what}: {e.GetType().Name}: {e.Message.Trim()}");
        }
    }

    public static JsonArray Array(IEnumerable<JsonObject> rows) => new(rows.Select(r => (JsonNode?)r).ToArray());

    private static JsonNode? Value(ManagementBaseObject item, string name)
    {
        PropertyData property;
        try { property = item.Properties[name]; }
        catch (ManagementException) { return null; }          // property not on this Windows version
        var value = property.Value;
        if (value is null) return null;
        if (property.IsArray && value is System.Array array)
        {
            var list = new JsonArray();
            foreach (var element in array) list.Add(Scalar(element, property.Type));
            return list;
        }
        return Scalar(value, property.Type);
    }

    private static JsonNode? Scalar(object? value, CimType type)
    {
        switch (value)
        {
            case null: return null;
            case string s when type == CimType.DateTime: return WmiDate(s);
            case string s: { var t = s.Trim(); return t.Length == 0 ? null : JsonValue.Create(t); }
            case bool b: return JsonValue.Create(b);
            case char c: return JsonValue.Create(c.ToString());
            case byte or sbyte or short or ushort or int or uint or long: return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            case ulong u: return u <= long.MaxValue ? JsonValue.Create((long)u) : JsonValue.Create((double)u);
            case float or double: return JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            default: return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>WMI date text (yyyymmddHHMMSS.ffffff+UUU) as UTC ISO 8601, or null when unreadable.</summary>
    public static JsonNode? WmiDate(string s)
    {
        try { return JsonValue.Create(Iso(ManagementDateTimeConverter.ToDateTime(s).ToUniversalTime())); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or FormatException or ArgumentException) { return null; }
    }

    public static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
