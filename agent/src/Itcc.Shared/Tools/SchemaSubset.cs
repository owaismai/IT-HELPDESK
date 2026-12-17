// The small JSON-schema subset the ITCC server checks request bodies and tool parameters with, rewritten from
// itcc/server/core/validate.js so the agent judges params and tool output exactly as the server does: type object | string
// | integer | number | boolean | array | enum | any, enum, required, minLength/maxLength, minimum/maximum, pattern,
// minItems/maxItems, items, nullable, additionalProperties (false by default; true = any; a schema = every extra value).
// Error texts match the server's ("x: is required", "x: is not allowed", ...).
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Itcc.Shared.Tools;

public sealed record SchemaCheck(bool Ok, IReadOnlyList<string> Errors)
{
    public string Summary(int max = 10) => string.Join("; ", Errors.Take(max)) + (Errors.Count > max ? $"; and {Errors.Count - max} more" : "");
}

public static class SchemaSubset
{
    public static SchemaCheck Validate(JsonObject schema, JsonNode? value)
    {
        var errors = new List<string>();
        Check(schema, value, present: true, "", errors);
        return new SchemaCheck(errors.Count == 0, errors);
    }

    private static void Check(JsonObject schema, JsonNode? value, bool present, string path, List<string> errors)
    {
        var at = path.Length > 0 ? path : "(body)";
        var type = Str(schema["type"]) ?? (schema["enum"] is JsonArray ? "enum" : "any");
        if (!present) { errors.Add($"{at}: is required"); return; }
        if (value is null)
        {
            if (!Bool(schema["nullable"]) && type != "any") errors.Add($"{at}: must not be null");
            return;
        }
        var kind = value.GetValueKind();
        switch (type)
        {
            case "any":
            case "enum":
                break;
            case "string":
                if (kind != JsonValueKind.String) { errors.Add($"{at}: must be a string"); return; }
                var s = value.GetValue<string>();
                var length = JsLength(s);
                if (Num(schema["minLength"]) is { } minL && length < minL) errors.Add($"{at}: must be at least {Fmt(minL)} characters");
                if (Num(schema["maxLength"]) is { } maxL && length > maxL) errors.Add($"{at}: must be at most {Fmt(maxL)} characters");
                if (Str(schema["pattern"]) is { } pattern && !Matches(pattern, s)) errors.Add($"{at}: has the wrong format");
                break;
            case "integer":
            case "number":
                if (kind != JsonValueKind.Number || !TryDouble(value, out var d) || !double.IsFinite(d) || (type == "integer" && Math.Floor(d) != d))
                {
                    errors.Add($"{at}: must be {(type == "integer" ? "an integer" : "a number")}");
                    return;
                }
                if (Num(schema["minimum"]) is { } min && d < min) errors.Add($"{at}: must be at least {Fmt(min)}");
                if (Num(schema["maximum"]) is { } max && d > max) errors.Add($"{at}: must be at most {Fmt(max)}");
                break;
            case "boolean":
                if (kind is not (JsonValueKind.True or JsonValueKind.False)) errors.Add($"{at}: must be true or false");
                break;
            case "array":
                if (value is not JsonArray list) { errors.Add($"{at}: must be a list"); return; }
                if (Num(schema["minItems"]) is { } minI && list.Count < minI) errors.Add($"{at}: must have at least {Fmt(minI)} items");
                if (Num(schema["maxItems"]) is { } maxI && list.Count > maxI) errors.Add($"{at}: must have at most {Fmt(maxI)} items");
                if (schema["items"] is JsonObject items)
                {
                    for (var i = 0; i < list.Count; i++) Check(items, list[i], present: true, $"{path}[{i}]", errors);
                }
                break;
            case "object":
            {
                if (value is not JsonObject obj) { errors.Add($"{at}: must be an object"); return; }
                var props = schema["properties"] as JsonObject ?? new JsonObject();
                var extra = schema["additionalProperties"];        // missing = false (the server's default)
                var prefix = path.Length > 0 ? path + "." : "";
                if (schema["required"] is JsonArray required)
                {
                    foreach (var r in required)
                    {
                        if (Str(r) is { } name && !obj.ContainsKey(name)) errors.Add($"{prefix}{name}: is required");
                    }
                }
                foreach (var (key, child) in obj)
                {
                    var p = prefix + key;
                    if (props[key] is JsonObject propSchema) Check(propSchema, child, present: true, p, errors);
                    else if (props.ContainsKey(key)) { }           // a property declared as something other than a schema: nothing to check
                    else if (extra is null || extra.GetValueKind() == JsonValueKind.False) errors.Add($"{p}: is not allowed");
                    else if (extra is JsonObject extraSchema) Check(extraSchema, child, present: true, p, errors);
                }
                break;
            }
            default:
                errors.Add($"{at}: schema has unknown type {type}");
                break;
        }
        if (schema["enum"] is JsonArray choices && !choices.Any(c => SameValue(c, value)))
            errors.Add($"{at}: must be one of {string.Join(", ", choices.Select(JsText))}");
    }

    /// <summary>JavaScript's === for JSON values: equal strings, numbers, booleans or both null; objects and lists never.</summary>
    private static bool SameValue(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        var ka = a.GetValueKind();
        if (ka != b.GetValueKind()) return false;
        return ka switch
        {
            JsonValueKind.String => a.GetValue<string>() == b.GetValue<string>(),
            JsonValueKind.Number => TryDouble(a, out var x) && TryDouble(b, out var y) && x == y,
            JsonValueKind.True or JsonValueKind.False => true,
            _ => false,
        };
    }

    /// <summary>How Array.join shows a value: text as is, numbers in JavaScript form, null as empty.</summary>
    private static string JsText(JsonNode? n) => n is null ? "" : n.GetValueKind() switch
    {
        JsonValueKind.String => n.GetValue<string>(),
        JsonValueKind.Number => TryDouble(n, out var d) ? Fmt(d) : n.ToJsonString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => n.ToJsonString(),
    };

    /// <summary>JavaScript's string length counts UTF-16 code units, as .NET does.</summary>
    private static int JsLength(string s) => s.Length;

    private static bool Matches(string pattern, string value)
    {
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static bool Bool(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;
    private static double? Num(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && TryDouble(v, out var d) ? d : null;

    public static bool TryDouble(JsonNode n, out double d)
    {
        d = 0;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue(out d)) return true;
        if (v.TryGetValue<long>(out var l)) { d = l; return true; }
        if (v.TryGetValue<int>(out var i)) { d = i; return true; }
        if (v.TryGetValue<decimal>(out var m)) { d = (double)m; return true; }
        if (v.TryGetValue<JsonElement>(out var e) && e.ValueKind == JsonValueKind.Number) { d = e.GetDouble(); return true; }
        return false;
    }

    private static string Fmt(double d) => Itcc.Shared.Canonical.FormatNumber(d);
}
