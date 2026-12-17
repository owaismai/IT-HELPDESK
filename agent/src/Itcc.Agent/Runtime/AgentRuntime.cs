// The agent service itself (`itcc-agent run`): waits until the PC is enrolled, then runs the heartbeat loop, the job
// poller and the session monitor (one ITCC helper per signed-in user) side by side. After a self-update (sys.agent_update)
// it ends with exit code 75 so ITCC Host switches to the new version. When the server retires the PC it records that and goes quiet (it does not exit, so ITCC Host
// does not keep restarting it).
using Itcc.Agent.Api;
using Itcc.Shared.Config;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed class AgentRuntime(AgentPaths paths, ILoggerFactory loggers, IHostApplicationLifetime lifetime, AgentPartsOptions? options = null) : BackgroundService
{
    private readonly ILogger _logger = loggers.CreateLogger<AgentRuntime>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal stop
        }
        catch (Exception e)
        {
            // Exit with an error so ITCC Host (or the service manager) restarts the agent.
            _logger.LogCritical(e, "The agent stopped on an unexpected error");
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        paths.EnsureDataFolders();
        var settings = new SettingsStore(paths.SettingsFile);
        _logger.LogInformation("ITCC Agent {Version} starting; data in {DataDir}", AgentInfo.Version, paths.DataDir);
        // The "ITCC Support" Start menu entry and its stable target (self-updated PCs have no MSI copy of them).
        StartMenuEntry.Ensure(paths, loggers.CreateLogger("Itcc.Agent.StartMenu"));
        // PowerShell 7 and the WinGet module, when this install did not bundle them (the small Mikroserv download does not).
        PwshProvisioner.StartInBackground(paths, loggers.CreateLogger("Itcc.Agent.Pwsh"), ct);
        // Old version folders (every self-update left one for good), once the host has kept this version.
        VersionFolders.PruneLater(paths, loggers.CreateLogger("Itcc.Agent.Versions"), ct);

        while (!settings.Reload().IsEnrolled)
        {
            _logger.LogWarning("This PC is not enrolled yet. Run: itcc-agent enrol --code XXXX-XXXX --server https://...  (checking again in 60 s)");
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        }
        if (settings.Snapshot().DeviceStatus == DeviceStatuses.Retired)
        {
            await IdleRetiredAsync(ct);
            return;
        }

        // The device key must open before anything is sent: a TPM that was cleared or switched off, or a DPAPI blob from another
        // PC, would only give bad_signature answers. Say why (log + state\key_problem.txt for `status`) and look again every 5 minutes.
        var keyType = settings.Snapshot().KeyType ?? Keys.KeyStores.Dpapi;
        var keyStore = options?.Keys ?? Keys.KeyStores.Create(keyType, paths.Keys, loggers.CreateLogger("Itcc.Agent.Keys"));
        while (Keys.KeyStores.Check(keyStore) is { } problem)
        {
            StateFiles.WriteKeyProblem(paths.KeyStatusFile, problem);
            _logger.LogCritical("The device key cannot be used: {Problem}. The agent does not talk to the server until it can (checking again in 5 minutes).", problem);
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
        StateFiles.WriteKeyProblem(paths.KeyStatusFile, null);
        _logger.LogInformation("Device key: {KeyType}", keyStore.KeyType);

        var partsOptions = options ?? new AgentPartsOptions { Keys = keyStore };
        // After sys.agent_update has reported its result: end with the update exit code, so ITCC Host switches at once.
        partsOptions.RequestExit ??= (code, why) =>
        {
            _logger.LogWarning("Ending the agent for a self-update ({Why}); exit code {Code}", why, code);
            Environment.ExitCode = code;
            lifetime.StopApplication();
        };
        using var parts = AgentParts.Create(paths, settings, loggers, partsOptions);
        _logger.LogInformation("Device {DeviceId} talking to {Server}", settings.Snapshot().DeviceId, settings.Snapshot().ServerUrl);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = parts.Heartbeat.RunAsync(both.Token);
        var poller = parts.Poller.RunAsync(both.Token);
        var sessions = parts.Sessions.RunAsync(both.Token);
        await Task.WhenAny(heartbeat, poller);       // either loop ends only when stopped, retired or broken
        await both.CancelAsync();
        try
        {
            await Task.WhenAll(heartbeat, poller);
        }
        catch (DeviceRetiredException)
        {
            settings.Update(s => { s.DeviceStatus = DeviceStatuses.Retired; s.RetiredAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture); });
            _logger.LogWarning("The server has retired this PC. The agent stops talking to it.");
            await IdleRetiredAsync(ct);
        }
        finally
        {
            try { await sessions; }
            catch (OperationCanceledException) { }        // the monitor stops its helpers on the way out
        }
    }

    private async Task IdleRetiredAsync(CancellationToken ct)
    {
        _logger.LogWarning("This PC is retired: the agent does nothing until it is uninstalled or enrolled again.");
        await Task.Delay(Timeout.Infinite, ct);
    }
}
