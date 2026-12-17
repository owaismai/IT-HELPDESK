// ITCC Host's loop (every 5 s): read versions/current.json and pending.json, act on HostDecision, and keep
// versions/<version>/itcc-agent.exe running as a child, restarting it after 5/30/60 s if it exits (at once after exit code
// 75, the agent's "switch to pending.json now"). Its output goes to logs/agent.log (rotated at 10 MB). Writes
// versions/rollback.json {from,to,reason,at} when it rolls back and versions/committed.json {version,previous,at} when a new
// version is kept; the agent reports both to the server (event agent_update).
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Itcc.Host;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(CurrentVersion))]
[JsonSerializable(typeof(PendingFile))]
[JsonSerializable(typeof(RollbackFile))]
[JsonSerializable(typeof(CommittedFile))]
internal sealed partial class HostJson : JsonSerializerContext;

/// <summary>versions/pending.json, written by the agent's sys.agent_update: the version to switch to, and when.</summary>
public sealed record PendingFile(string Version, string? At = null);
public sealed record RollbackFile(string From, string To, string Reason, string At);
public sealed record CommittedFile(string Version, string? Previous, string At);

public sealed class HostWorker(string programDir, string dataDir, string? dataDirArg, ILogger<HostWorker> logger) : BackgroundService
{
    private string Versions => Path.Combine(programDir, "versions");
    private string CurrentFile => Path.Combine(Versions, "current.json");
    private string PendingPath => Path.Combine(Versions, "pending.json");
    private string AgentLog => Path.Combine(dataDir, "logs", "agent.log");
    private readonly object _logGate = new();
    private Process? _child;
    private DateTimeOffset _childStarted, _nextStart = DateTimeOffset.MinValue;
    private int _quickExits;
    private bool _saidWaiting;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("ITCC Host started; program folder {ProgramDir}, data {DataDir}", programDir, dataDir);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { Tick(); }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    logger.LogError("Host step failed: {Error}", e.Message);
                }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { StopChild("host stopping"); }
    }

    /// <summary>What the host sees on disk now: current.json, pending.json (and its age), the heartbeat file, whether the pending build has an agent.</summary>
    public static HostSnapshot ReadSnapshot(string programDir, string dataDir, long now, bool childRunning)
    {
        var versions = Path.Combine(programDir, "versions");
        var current = Read(Path.Combine(versions, "current.json"), HostJson.Default.CurrentVersion);
        var pendingPath = Path.Combine(versions, "pending.json");
        var pending = Read(pendingPath, HostJson.Default.PendingFile)?.Version;
        long? pendingAt = File.Exists(pendingPath) ? new DateTimeOffset(File.GetLastWriteTimeUtc(pendingPath)).ToUnixTimeSeconds() : null;
        var heartbeatFile = Path.Combine(dataDir, "state", "last_ok_heartbeat");
        long? beat = File.Exists(heartbeatFile) ? new DateTimeOffset(File.GetLastWriteTimeUtc(heartbeatFile)).ToUnixTimeSeconds() : null;
        var safePending = pending is not null && IsPlainVersion(pending);
        return new HostSnapshot(current, pending, safePending && File.Exists(AgentExeIn(Path.Combine(versions, pending!))), beat, now, childRunning, pendingAt);
    }

    /// <summary>The agent of a version folder: itcc-agent.exe on Windows; elsewhere (developer runs) itcc-agent, else itcc-agent.exe.</summary>
    public static string AgentExeIn(string versionDir)
    {
        if (OperatingSystem.IsWindows()) return Path.Combine(versionDir, "itcc-agent.exe");
        var plain = Path.Combine(versionDir, "itcc-agent");
        return File.Exists(plain) ? plain : Path.Combine(versionDir, "itcc-agent.exe");
    }

    private void Tick()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var snapshot = ReadSnapshot(programDir, dataDir, now, childRunning: _child is { HasExited: false });
        var current = snapshot.Current;
        var pending = snapshot.PendingVersion;
        var action = HostDecision.Decide(snapshot);
        switch (action)
        {
            case HostAction.WaitForAgentExit:
                if (!_saidWaiting)
                {
                    logger.LogInformation("Agent {Version} is ready in pending.json; waiting up to {Seconds:0} s for the running agent to report and end", pending, HostDecision.ExitGrace.TotalSeconds);
                    _saidWaiting = true;
                }
                return;                                  // keep the running agent as it is (no restart while it ends)
            case HostAction.SwitchToPending:
                _saidWaiting = false;
                StopChild($"switching to {pending}");
                Write(CurrentFile, new CurrentVersion(pending!, current?.Version, now, Trial: true), HostJson.Default.CurrentVersion);
                File.Delete(PendingPath);
                logger.LogWarning("Switched the agent from {From} to {To}; it must send an accepted heartbeat within 5 minutes", current?.Version, pending);
                _quickExits = 0;
                _nextStart = DateTimeOffset.MinValue;
                break;
            case HostAction.RejectPending:
                logger.LogWarning("Ignored pending agent version {Version}: no runnable build (or it is already current)", pending);
                File.Delete(PendingPath);
                break;
            case HostAction.Commit:
                Write(CurrentFile, current! with { Trial = false }, HostJson.Default.CurrentVersion);
                Write(Path.Combine(Versions, "committed.json"), new CommittedFile(current.Version, current.Previous,
                    DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)), HostJson.Default.CommittedFile);
                logger.LogInformation("Agent {Version} sent an accepted heartbeat; kept", current!.Version);
                break;
            case HostAction.Rollback:
                StopChild("rolling back");
                Write(CurrentFile, new CurrentVersion(current!.Previous!), HostJson.Default.CurrentVersion);
                var record = new RollbackFile(current.Version, current.Previous!, "no accepted heartbeat within 5 minutes of the switch",
                    DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
                Write(Path.Combine(Versions, "rollback.json"), record, HostJson.Default.RollbackFile);
                logger.LogError("Rolled the agent back from {From} to {To}: {Reason}", record.From, record.To, record.Reason);
                _quickExits = 0;
                _nextStart = DateTimeOffset.MinValue;
                break;
            case HostAction.Wait:
                logger.LogWarning("No agent installed ({File} missing); waiting", CurrentFile);
                return;
        }
        current = Read(CurrentFile, HostJson.Default.CurrentVersion);
        if (current is not null) KeepRunning(current.Version);
    }

    private void KeepRunning(string version)
    {
        if (_child is { HasExited: false }) return;
        if (_child is not null)
        {
            var ran = DateTimeOffset.UtcNow - _childStarted;
            if (_child.ExitCode == HostDecision.UpdateExitCode)
            {
                // The agent ended for a self-update, but pending.json was unusable (rejected above): start it again at once.
                logger.LogWarning("Agent exited for an update (code {Code}) but there is no usable pending version; restarting it", _child.ExitCode);
                _nextStart = DateTimeOffset.MinValue;
            }
            else
            {
                _quickExits = ran < TimeSpan.FromMinutes(10) ? _quickExits + 1 : 1;
                var delay = HostDecision.RestartDelay(_quickExits);
                logger.LogWarning("Agent exited with code {Code} after {Seconds:0} s; restarting in {Delay:0} s", _child.ExitCode, ran.TotalSeconds, delay.TotalSeconds);
                _nextStart = DateTimeOffset.UtcNow + delay;
            }
            _child.Dispose();
            _child = null;
        }
        if (DateTimeOffset.UtcNow < _nextStart) return;
        var exe = AgentExeIn(Path.Combine(Versions, version));
        if (!IsPlainVersion(version) || !File.Exists(exe)) throw new InvalidOperationException($"agent build {exe} is missing");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        start.ArgumentList.Add("run");
        if (dataDirArg is not null) { start.ArgumentList.Add("--data-dir"); start.ArgumentList.Add(dataDirArg); }
        start.ArgumentList.Add("--program-dir");
        start.ArgumentList.Add(programDir);
        var child = new Process { StartInfo = start };
        child.OutputDataReceived += (_, e) => AppendLog(e.Data);
        child.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        child.Start();
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        _child = child;
        _childStarted = DateTimeOffset.UtcNow;
        logger.LogInformation("Started agent {Version} (pid {Pid})", version, child.Id);
    }

    private void StopChild(string why)
    {
        if (_child is null) return;
        try
        {
            if (!_child.HasExited)
            {
                logger.LogInformation("Stopping agent pid {Pid}: {Why}", _child.Id, why);
                _child.Kill(entireProcessTree: true);
                _child.WaitForExit(10_000);
            }
        }
        catch (InvalidOperationException) { }
        _child.Dispose();
        _child = null;
    }

    private void AppendLog(string? line)
    {
        if (line is null) return;
        lock (_logGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AgentLog)!);
                if (File.Exists(AgentLog) && new FileInfo(AgentLog).Length > 10 * 1024 * 1024) File.Move(AgentLog, AgentLog + ".1", overwrite: true);
                File.AppendAllText(AgentLog, line + Environment.NewLine);
            }
            catch (IOException) { }      // a log line is never worth stopping the host
        }
    }

    /// <summary>A version names a folder, so only plain text like "0.3.0" or "0.4.0-beta1" is accepted.</summary>
    internal static bool IsPlainVersion(string v) => v.Length is > 0 and <= 40 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && !v.Contains("..", StringComparison.Ordinal);

    private static T? Read<T>(string file, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : class =>
        File.Exists(file) ? JsonSerializer.Deserialize(File.ReadAllText(file), info) : null;

    private static void Write<T>(string file, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, info));
        File.Move(temp, file, overwrite: true);
    }
}
