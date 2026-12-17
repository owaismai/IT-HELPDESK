// The helper's user-step executor: runs one run_user_step the agent sent over the helper's own pipe, in the signed-in
// user's context, with the same contract as the agent's SYSTEM runs (powershell.exe -NoProfile -NonInteractive
// -ExecutionPolicy Bypass -File run.ps1 -ParamsFile params.json, timeout that kills the process tree, stdout/stderr capped
// at 256 K characters each). The script's bytes must hash to the sha256 the agent sent (the signed manifest's value), or
// nothing runs. run.ps1 and params.json go into %LOCALAPPDATA%\ITCC\run-<id>-<random>, deleted afterwards; TEMP stays the
// user's own temp folder. The answer is a step_result that fits into one pipe frame (stdout/stderr cut in the middle if not).
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Shared.Tools;

namespace Itcc.Shared.Helper;

public sealed class UserStepExecutor(IProcessRunner runner, string runRoot, string tempDirectory)
{
    /// <summary>Room left in a frame for stdout + stderr (UTF-8 bytes) before the JSON around them.</summary>
    public const int OutputBudgetBytes = 640 * 1024;

    public IProcessRunner Runner => runner;

    /// <summary>Runs a step that HelperMessages.Parse already accepted; never throws for a bad step, it answers with an error.</summary>
    public async Task<HelperMessage> RunAsync(HelperMessage step, CancellationToken ct)
    {
        var id = step.Id!;
        var scriptBytes = ScriptProcess.Utf8NoBom.GetBytes(step.Script ?? "");
        var actual = Sha256.Hex(scriptBytes);
        if (actual != step.ScriptSha256)
            return Refused(id, $"sha256_mismatch: the script's sha256 is {actual}, the agent said {step.ScriptSha256}; nothing ran");
        JsonObject parameters;
        try
        {
            parameters = JsonNode.Parse(step.ParamsJson ?? "", documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject
                ?? throw new JsonException("not an object");
            _ = parameters.Count;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return Refused(id, $"bad_params: params_json is not a JSON object ({e.Message}); nothing ran");
        }
        if (runner.Unavailable is { } why) return Refused(id, $"runner_unavailable: {why}");

        Directory.CreateDirectory(runRoot);
        var dir = Path.Combine(runRoot, $"run-{id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        ProcessOutcome outcome;
        try
        {
            var script = Path.Combine(dir, "run.ps1");
            var paramsFile = Path.Combine(dir, "params.json");
            await File.WriteAllBytesAsync(script, scriptBytes, ct);
            if (Sha256.Hex(await File.ReadAllBytesAsync(script, ct)) != step.ScriptSha256)
                return Refused(id, "sha256_mismatch: the script changed on disk before it ran; nothing ran");
            // ToJsonString escapes non-ASCII as \uXXXX, so Windows PowerShell 5.1 reads the file right in any code page.
            await File.WriteAllBytesAsync(paramsFile, ScriptProcess.Utf8NoBom.GetBytes(parameters.ToJsonString()), ct);
            var timeout = TimeSpan.FromSeconds(Math.Clamp(step.TimeoutS ?? 300, HelperMessages.MinStepTimeoutS, HelperMessages.MaxStepTimeoutS));
            outcome = await runner.RunAsync(new ProcessRequest(script, paramsFile, dir, tempDirectory, timeout), ct);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var parsed = ResultParser.Parse(outcome.Stdout);
        return Fit(new HelperMessage
        {
            Type = HelperTypes.StepResult,
            Id = id,
            ExitCode = outcome.TimedOut ? null : outcome.ExitCode,
            Stdout = outcome.Stdout,
            Stderr = outcome.Stderr,
            StdoutTruncated = outcome.StdoutTruncated,
            StderrTruncated = outcome.StderrTruncated,
            ResultJson = parsed.Output?.ToJsonString(),
            TimedOut = outcome.TimedOut,
            DurationMs = (long)outcome.Duration.TotalMilliseconds,
            Error = outcome.StartError is { } start ? Limit($"runner_unavailable: {start}") : null,
        });
    }

    /// <summary>The step result cut until its frame fits (stdout/stderr keep their start and end; the result line is last).</summary>
    public static HelperMessage Fit(HelperMessage result)
    {
        for (var budget = OutputBudgetBytes; ; budget /= 2)
        {
            var (stdout, stderr, cut) = LogText.Fit(result.Stdout ?? "", result.Stderr ?? "", budget);
            var fitted = Copy(result, stdout, stderr, cut);
            if (fitted.ResultJson is { Length: > 256 * 1024 }) fitted.ResultJson = null;   // the agent parses stdout itself
            try
            {
                HelperFrames.Encode(HelperMessages.ToJson(fitted));
                return fitted;
            }
            catch (HelperProtocolException) when (budget > 1024)
            {
                // still too large (control characters are escaped as six bytes each): cut more
            }
        }
    }

    private static HelperMessage Copy(HelperMessage r, string stdout, string stderr, bool cut) => new()
    {
        Type = r.Type, Id = r.Id, ExitCode = r.ExitCode, Stdout = stdout, Stderr = stderr,
        StdoutTruncated = (r.StdoutTruncated ?? false) || (cut && stdout != r.Stdout),
        StderrTruncated = (r.StderrTruncated ?? false) || (cut && stderr != r.Stderr),
        ResultJson = r.ResultJson, TimedOut = r.TimedOut, DurationMs = r.DurationMs, Error = r.Error,
    };

    private static HelperMessage Refused(string id, string error) =>
        new() { Type = HelperTypes.StepResult, Id = id, TimedOut = false, Stdout = "", Stderr = "", Error = Limit(error) };

    private static string Limit(string s) => s.Length > 2000 ? s[..2000] : s;
}
