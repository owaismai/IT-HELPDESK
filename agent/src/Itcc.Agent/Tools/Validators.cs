// The two checks the tool runner makes with SchemaSubset: the job's params against the tool's params_schema from the
// signed manifest (again, after the server: defence in depth, planning/06 9.2), and a tool's output against its
// output_schema when the manifest carries one.
using System.Text.Json.Nodes;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Tools;

public static class ParamsValidator
{
    /// <summary>Params ({} when none) against the manifest's params_schema. No schema in the manifest = only {} is accepted.</summary>
    public static SchemaCheck Check(JsonObject? paramsSchema, JsonObject? parameters)
    {
        parameters ??= new JsonObject();
        if (paramsSchema is null)
            return parameters.Count == 0 ? new SchemaCheck(true, []) : new SchemaCheck(false, ["the manifest gives no params_schema for this tool, so no parameters are accepted"]);
        return SchemaSubset.Validate(paramsSchema, parameters);
    }
}

public static class OutputValidator
{
    /// <summary>The tool's output against output_schema; with no schema only "it is an object whose ok, if any, is true/false" is checked.</summary>
    public static SchemaCheck Check(JsonObject? outputSchema, JsonObject output)
    {
        if (outputSchema is not null) return SchemaSubset.Validate(outputSchema, output);
        if (output["ok"] is { } ok && ok.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            return new SchemaCheck(false, ["ok: must be true or false"]);
        return new SchemaCheck(true, []);
    }
}
