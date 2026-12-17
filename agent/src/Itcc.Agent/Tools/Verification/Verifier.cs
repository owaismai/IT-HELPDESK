// Evaluates a tool's (or catalogue item's) verification rule right after it ran (planning/07 10.1, 03 5.3): the kinds
// service_state, registry_exists, registry_value, registry_version, file_exists, file_version, msi_product_code,
// printer_present, printer_driver_present, winget_installed and output_schema, combined with {all:[...]} / {any:[...]}. The answer is {ok, detail}.
// A rule the agent cannot evaluate (unknown kind, missing field, probe unavailable) is ok:false with "not evaluable: ...":
// it never says ok without evidence. Kind "none" checks nothing: the runner then sends no verify (the job ends Succeeded).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools.Verification;

public sealed record VerifyOutcome(bool Ok, string Detail)
{
    public JsonObject ToJson() => new() { ["ok"] = Ok, ["detail"] = Detail.Length > 2000 ? Detail[..2000] : Detail };
    public static VerifyOutcome NotEvaluable(string why) => new(false, $"not evaluable: {why}");
}

/// <summary>What the rule may refer to besides the PC: the job's params (service_param) and the tool's output (output_schema).</summary>
public sealed record VerifyContext(JsonObject? Params, JsonObject? Output, JsonObject? OutputSchema);

public static partial class Verifier
{
    public const int MaxDepth = 8;

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex ProductCode();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$")]
    private static partial Regex WingetId();

    [GeneratedRegex(@"^[A-Za-z0-9_.$ -]{1,256}$")]
    private static partial Regex ServiceName();

    /// <summary>True when the rule checks nothing (missing, or kind "none"): the result then carries no verify at all.</summary>
    public static bool ChecksNothing(JsonNode? rule) =>
        rule is null || (rule is JsonObject o && Str(o["kind"]) == "none" && !o.ContainsKey("all") && !o.ContainsKey("any"));

    public static VerifyOutcome Evaluate(JsonNode? rule, IVerificationProbes probes, VerifyContext? context = null) =>
        Evaluate(rule, probes, context, 0);

    private static VerifyOutcome Evaluate(JsonNode? rule, IVerificationProbes probes, VerifyContext? context, int depth)
    {
        if (depth > MaxDepth) return VerifyOutcome.NotEvaluable($"rule nested deeper than {MaxDepth}");
        if (rule is not JsonObject r) return VerifyOutcome.NotEvaluable("the rule is not a JSON object");
        if (r["all"] is JsonArray all) return Combine(all, probes, context, depth, needAll: true);
        if (r["any"] is JsonArray any) return Combine(any, probes, context, depth, needAll: false);
        var kind = Str(r["kind"]);
        try
        {
            return kind switch
            {
                null => VerifyOutcome.NotEvaluable("the rule has no kind (and no all/any)"),
                "none" => VerifyOutcome.NotEvaluable("kind none checks nothing"),
                "service_state" => ServiceState(r, probes, context),
                "registry_exists" => RegistryExists(r, probes),
                "registry_value" => RegistryValue(r, probes),
                "registry_version" => RegistryVersion(r, probes),
                "file_exists" => FileExists(r, probes),
                "file_version" => FileVersion(r, probes),
                "msi_product_code" => MsiProductCode(r, probes),
                "printer_present" => PrinterPresent(r, probes),
                "printer_driver_present" => PrinterDriverPresent(r, probes),
                "winget_installed" => WingetInstalled(r, probes),
                "output_schema" => OutputSchema(context),
                _ => VerifyOutcome.NotEvaluable($"unknown rule kind '{kind}'"),
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return VerifyOutcome.NotEvaluable($"{kind}: {e.GetType().Name}: {e.Message}");
        }
    }

    private static VerifyOutcome Combine(JsonArray rules, IVerificationProbes probes, VerifyContext? context, int depth, bool needAll)
    {
        var name = needAll ? "all" : "any";
        if (rules.Count == 0) return VerifyOutcome.NotEvaluable($"'{name}' has no rules");
        var outcomes = rules.Select(x => Evaluate(x, probes, context, depth + 1)).ToList();
        var ok = needAll ? outcomes.All(o => o.Ok) : outcomes.Any(o => o.Ok);
        var passed = outcomes.Count(o => o.Ok);
        return new VerifyOutcome(ok, $"{name} of {outcomes.Count} ({passed} passed): " + string.Join("; ", outcomes.Select(o => $"[{(o.Ok ? "ok" : "not ok")}] {o.Detail}")));
    }

    // ---- kinds -------------------------------------------------------------------------------------------------------

    private static VerifyOutcome ServiceState(JsonObject r, IVerificationProbes probes, VerifyContext? context)
    {
        var service = Str(r["service"]);
        if (service is null && Str(r["service_param"]) is { } param)
        {
            if (context?.Params is null) return VerifyOutcome.NotEvaluable($"service_param '{param}' needs the job's params");
            service = Str(context.Params[param]);
            if (service is null) return VerifyOutcome.NotEvaluable($"param '{param}' is not text");
        }
        if (service is null) return VerifyOutcome.NotEvaluable("service_state needs service or service_param");
        if (!ServiceName().IsMatch(service)) return VerifyOutcome.NotEvaluable($"'{service}' is not a plain service name");
        var want = Str(r["state"]);
        var wanted = want is null ? null : new[] { "Running", "Stopped" }.FirstOrDefault(s => string.Equals(s, want, StringComparison.OrdinalIgnoreCase));
        if (wanted is null) return VerifyOutcome.NotEvaluable($"state must be Running or Stopped, not '{want}'");
        var p = probes.ServiceState(service);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (p.Value is null) return new VerifyOutcome(false, $"service {service} does not exist");
        var ok = string.Equals(p.Value, wanted, StringComparison.OrdinalIgnoreCase);
        return new VerifyOutcome(ok, ok ? $"service {service} is {p.Value}" : $"service {service} is {p.Value}, expected {wanted}");
    }

    private static (string Hive, string Path, string Display)? Key(JsonObject r, out VerifyOutcome? problem)
    {
        problem = null;
        var hive = NormaliseHive(Str(r["hive"]));
        var path = Str(r["path"])?.Trim('\\');
        if (hive is null) { problem = VerifyOutcome.NotEvaluable($"hive '{Str(r["hive"])}' must be HKLM, HKU, HKCR or HKCU"); return null; }
        if (string.IsNullOrEmpty(path)) { problem = VerifyOutcome.NotEvaluable("registry rule needs a path"); return null; }
        return (hive, path, $@"{hive}\{path}");
    }

    private static VerifyOutcome RegistryExists(JsonObject r, IVerificationProbes probes)
    {
        if (Key(r, out var problem) is not { } key) return problem!;
        var value = Str(r["value"]);
        var p = probes.Registry(key.Hive, key.Path, value);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (!p.Value.KeyExists) return new VerifyOutcome(false, $"{key.Display} does not exist");
        if (value is null) return new VerifyOutcome(true, $"{key.Display} exists");
        return p.Value.ValueExists ? new VerifyOutcome(true, $"{key.Display} has value {value}") : new VerifyOutcome(false, $"{key.Display} has no value {value}");
    }

    private static VerifyOutcome RegistryValue(JsonObject r, IVerificationProbes probes)
    {
        if (Key(r, out var problem) is not { } key) return problem!;
        var value = Str(r["value"]);
        if (value is null) return VerifyOutcome.NotEvaluable("registry_value needs value (the value name)");
        if (!r.ContainsKey("equals")) return VerifyOutcome.NotEvaluable("registry_value needs equals");
        var expected = r["equals"];
        var p = probes.Registry(key.Hive, key.Path, value);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (!p.Value.KeyExists) return new VerifyOutcome(false, $"{key.Display} does not exist");
        if (!p.Value.ValueExists) return new VerifyOutcome(false, $"{key.Display} has no value {value}");
        var ok = ValuesEqual(p.Value.Value, expected);
        var shown = Show(p.Value.Value);
        return new VerifyOutcome(ok, ok ? $@"{key.Display}\{value} = {shown}" : $@"{key.Display}\{value} = {shown}, expected {Show(expected)}");
    }

    private static VerifyOutcome RegistryVersion(JsonObject r, IVerificationProbes probes)
    {
        if (Key(r, out var problem) is not { } key) return problem!;
        var value = Str(r["value"]);
        var op = Str(r["op"]);
        var version = Text(r["version"]);
        if (value is null || version is null) return VerifyOutcome.NotEvaluable("registry_version needs value and version");
        if (op is null || !VersionCompare.Operators.Contains(op)) return VerifyOutcome.NotEvaluable($"op must be one of {string.Join(" ", VersionCompare.Operators)}, not '{op}'");
        var p = probes.Registry(key.Hive, key.Path, value);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (!p.Value.KeyExists) return new VerifyOutcome(false, $"{key.Display} does not exist");
        if (!p.Value.ValueExists) return new VerifyOutcome(false, $"{key.Display} has no value {value}");
        var actual = Text(p.Value.Value);
        return CompareVersions($@"{key.Display}\{value}", actual, op, version);
    }

    private static VerifyOutcome FileExists(JsonObject r, IVerificationProbes probes)
    {
        if (Str(r["path"]) is not { } raw) return VerifyOutcome.NotEvaluable("file_exists needs path");
        var path = probes.ExpandPath(raw);
        if (!path.Evaluable) return VerifyOutcome.NotEvaluable(path.Why!);
        var p = probes.FileExists(path.Value);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        return p.Value ? new VerifyOutcome(true, $"{path.Value} exists") : new VerifyOutcome(false, $"{path.Value} does not exist");
    }

    private static VerifyOutcome FileVersion(JsonObject r, IVerificationProbes probes)
    {
        if (Str(r["path"]) is not { } raw) return VerifyOutcome.NotEvaluable("file_version needs path");
        var op = Str(r["op"]);
        var version = Text(r["version"]);
        if (version is null) return VerifyOutcome.NotEvaluable("file_version needs version");
        if (op is null || !VersionCompare.Operators.Contains(op)) return VerifyOutcome.NotEvaluable($"op must be one of {string.Join(" ", VersionCompare.Operators)}, not '{op}'");
        var path = probes.ExpandPath(raw);
        if (!path.Evaluable) return VerifyOutcome.NotEvaluable(path.Why!);
        var p = probes.FileVersion(path.Value);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (!p.Value.Exists) return new VerifyOutcome(false, $"{path.Value} does not exist");
        if (p.Value.Version is null) return new VerifyOutcome(false, $"{path.Value} has no version information");
        return CompareVersions(path.Value, p.Value.Version, op, version);
    }

    private static VerifyOutcome MsiProductCode(JsonObject r, IVerificationProbes probes)
    {
        var code = Str(r["code"]);
        if (code is null || !ProductCode().IsMatch(code)) return VerifyOutcome.NotEvaluable($"'{code}' is not an MSI product code {{GUID}}");
        var p = probes.MsiProduct(code);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        return p.Value is null ? new VerifyOutcome(false, $"MSI product {code} is not installed") : new VerifyOutcome(true, $"MSI product {code} is installed ({p.Value})");
    }

    private static VerifyOutcome PrinterPresent(JsonObject r, IVerificationProbes probes)
    {
        var name = Str(r["name"]);
        if (string.IsNullOrWhiteSpace(name)) return VerifyOutcome.NotEvaluable("printer_present needs name");
        var p = probes.PrinterPresent(name);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        return p.Value ? new VerifyOutcome(true, $"printer {name} is present") : new VerifyOutcome(false, $"printer {name} is not present");
    }

    private static VerifyOutcome PrinterDriverPresent(JsonObject r, IVerificationProbes probes)
    {
        var name = Str(r["name"]);
        if (string.IsNullOrWhiteSpace(name)) return VerifyOutcome.NotEvaluable("printer_driver_present needs name");
        var p = probes.PrinterDriverPresent(name);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        return p.Value ? new VerifyOutcome(true, $"printer driver {name} is installed") : new VerifyOutcome(false, $"printer driver {name} is not installed");
    }

    private static VerifyOutcome WingetInstalled(JsonObject r, IVerificationProbes probes)
    {
        var id = Str(r["id"]);
        if (id is null || !WingetId().IsMatch(id)) return VerifyOutcome.NotEvaluable($"'{id}' is not a plain winget package id");
        var min = Text(r["min_version"]);
        var p = probes.WingetInstalledVersion(id);
        if (!p.Evaluable) return VerifyOutcome.NotEvaluable(p.Why!);
        if (p.Value is null) return new VerifyOutcome(false, $"winget package {id} is not installed");
        if (min is null) return new VerifyOutcome(true, $"winget package {id} is installed (version {(p.Value.Length > 0 ? p.Value : "unknown")})");
        return CompareVersions($"winget package {id}", p.Value, ">=", min);
    }

    private static VerifyOutcome OutputSchema(VerifyContext? context)
    {
        if (context is null) return VerifyOutcome.NotEvaluable("output_schema is checked only after a tool run");
        if (context.Output is null) return new VerifyOutcome(false, "the tool gave no ITCC_RESULT line");
        if (context.Output["ok"] is not { } ok || ok.GetValueKind() != JsonValueKind.True) return new VerifyOutcome(false, "the tool's result does not say ok: true");
        if (context.OutputSchema is null)
            return new VerifyOutcome(true, "result line present and ok is true (the manifest carries no output_schema, so its fields were not checked)");
        var check = SchemaSubset.Validate(context.OutputSchema, context.Output);
        return check.Ok ? new VerifyOutcome(true, "result line present, ok is true and it matches output_schema")
            : new VerifyOutcome(false, $"the result does not match output_schema: {check.Summary()}");
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static VerifyOutcome CompareVersions(string what, string? actual, string op, string wanted)
    {
        var holds = VersionCompare.Satisfies(actual, op, wanted);
        if (holds is null) return VerifyOutcome.NotEvaluable($"{what} has version '{actual}', which cannot be compared with '{wanted}'");
        return new VerifyOutcome(holds.Value, $"{what} version {actual} {(holds.Value ? "" : "is not ")}{op} {wanted}".Replace("  ", " "));
    }

    public static string? NormaliseHive(string? hive) => hive?.Trim().ToUpperInvariant() switch
    {
        "HKLM" or "HKEY_LOCAL_MACHINE" => "HKLM",
        "HKU" or "HKEY_USERS" => "HKU",
        "HKCR" or "HKEY_CLASSES_ROOT" => "HKCR",
        "HKCU" or "HKEY_CURRENT_USER" => "HKCU",
        _ => null,
    };

    /// <summary>
    /// Registry value against the rule's "equals": numbers numerically, text without regard to case, a number against
    /// text by its decimal form, true/false as 1/0, lists item by item.
    /// </summary>
    public static bool ValuesEqual(JsonNode? actual, JsonNode? expected)
    {
        if (actual is null || expected is null) return actual is null && expected is null;
        if (actual is JsonArray a)
        {
            return expected is JsonArray e && a.Count == e.Count && a.Zip(e).All(pair => ValuesEqual(pair.First, pair.Second));
        }
        if (expected is JsonArray) return false;
        var ek = expected.GetValueKind();
        if (ek is JsonValueKind.True or JsonValueKind.False) return Number(actual) is { } n && n == (ek == JsonValueKind.True ? 1 : 0);
        if (Number(actual) is { } x && Number(expected) is { } y) return x == y;
        var at = Text(actual);
        var et = Text(expected);
        return at is not null && et is not null && string.Equals(at, et, StringComparison.OrdinalIgnoreCase);
    }

    private static double? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        return v.GetValueKind() == JsonValueKind.Number && SchemaSubset.TryDouble(v, out var d) ? d : null;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Text, or a number in invariant form (for versions written as 24.08 without quotes).</summary>
    private static string? Text(JsonNode? n) => n is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.TryGetValue<long>(out var l) ? l.ToString(CultureInfo.InvariantCulture) : v.ToJsonString(),
            _ => null,
        }
        : null;

    private static string Show(JsonNode? n) => n is null ? "null" : n.ToJsonString();
}
