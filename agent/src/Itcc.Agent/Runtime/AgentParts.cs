// Puts the agent together from its settings: the key store, the signed API client, inventory, heartbeat, manifest
// check, tool runner (manifest store, tool store, package store, process runner, verification probes, native tools with the
// self-updater), job poller, the helper side (helper hub, session monitor, staff links, events) and the agent_update events. The service, the CLI commands and the tests all build
// the agent through here.
using System.Net;
using System.Security.Cryptography;
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Agent.Keys;
using Itcc.Agent.Sessions;
using Itcc.Agent.Tools;
using Itcc.Agent.Tools.Verification;
using Itcc.Agent.Updates;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Journal;
using Microsoft.Extensions.Logging;
using Itcc.Shared.Tools;

namespace Itcc.Agent.Runtime;

public sealed class AgentPartsOptions
{
    public IReadOnlyList<IInventoryCollector>? Collectors { get; init; }
    public IStatusProvider? Status { get; init; }
    public HttpMessageHandler? Handler { get; init; }
    public RetryOptions? Retry { get; init; }
    public IClock? Clock { get; init; }
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    public IKeyStore? Keys { get; init; }
    public IProcessRunner? ProcessRunner { get; init; }
    /// <summary>The runner of runtime "pwsh7" tools (backlog 2.10); default ITCC's own PowerShell 7 under the program folder.</summary>
    public IProcessRunner? Pwsh7Runner { get; init; }
    public IVerificationProbes? Probes { get; init; }
    public ToolRunnerSettings? RunnerSettings { get; init; }
    public IUserSessions? Sessions { get; init; }
    public HelperPipeOptions? HelperPipe { get; init; }
    public TimeSpan? SessionCheckEvery { get; init; }
    /// <summary>
    /// How the agent ends itself after a self-update is reported (exit code, reason). The service sets it (AgentRuntime: exit
    /// code + StopApplication); tests record it; null = only the runner's ExitRequested flag is set.
    /// </summary>
    public Action<int, string>? RequestExit { get; set; }
    /// <summary>The version this agent says it runs (tests; default AgentInfo.Version).</summary>
    public string? RunningVersion { get; init; }
    /// <summary>The Windows Update Agent (tests: FakeUpdateAgent); default the real one on Windows, none elsewhere.</summary>
    public Updates.IUpdateAgent? Updates { get; init; }
    /// <summary>
    /// true = an agent without a Windows Update Agent whatever the OS (the wu.* tools answer wua_unavailable, the updates
    /// section is "not measured"): how a test gets that path on Windows too. Ignored when <see cref="Updates"/> is set.
    /// </summary>
    public bool NoUpdateAgent { get; init; }
    public Updates.UpdateSearchOptions? UpdateSearch { get; init; }
    /// <summary>The hotfix list of the updates section (tests); default Win32_QuickFixEngineering on Windows.</summary>
    public Func<System.Text.Json.Nodes.JsonNode?>? Hotfixes { get; init; }
}

public sealed class AgentParts : IDisposable
{
    public required AgentPaths Paths { get; init; }
    public required SettingsStore Settings { get; init; }
    public required ApiClient Api { get; init; }
    public required ServerAdjustedClock Clock { get; init; }
    public required InventoryService Inventory { get; init; }
    public required StateFiles State { get; init; }
    public required ManifestSync Manifest { get; init; }
    public required Heartbeat Heartbeat { get; init; }
    public required JobPoller Poller { get; init; }
    public required ToolRunner Runner { get; init; }
    public required ToolStore Tools { get; init; }
    public required IJobJournal Journal { get; init; }
    public required HttpClient Http { get; init; }
    public required HelperHub Helpers { get; init; }
    public required AgentEvents Events { get; init; }
    public required StaffTokens StaffTokens { get; init; }
    public required SupportSwitch Support { get; init; }
    public required SessionMonitor Sessions { get; init; }
    public required ManifestStore Manifests { get; init; }
    public required PackageStore Packages { get; init; }
    public required AgentUpdater Updater { get; init; }
    public required AgentUpdateEvents UpdateEvents { get; init; }
    public required Updates.UpdatesInventory WindowsUpdates { get; init; }

    /// <summary>Where this agent version's helper is: &lt;program dir&gt;\versions\&lt;version&gt;\itcc-helper.exe.</summary>
    public static string HelperExe(AgentPaths paths) =>
        Path.Combine(paths.Versions, AgentInfo.Version, OperatingSystem.IsWindows() ? "itcc-helper.exe" : "itcc-helper");

    public static HttpClient NewHttpClient(Uri baseAddress, HttpMessageHandler? handler = null)
    {
        handler ??= new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,          // a redirect would change the signed path; never follow one
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        return new HttpClient(handler, disposeHandler: true) { BaseAddress = baseAddress };
    }

    public static AgentParts Create(AgentPaths paths, SettingsStore settings, ILoggerFactory loggers, AgentPartsOptions? options = null)
    {
        options ??= new AgentPartsOptions();
        var s = settings.Snapshot();
        var baseAddress = ApiClient.CheckServerUrl(s.ServerUrl, s.Env);
        var clock = new ServerAdjustedClock(options.Clock ?? SystemClock.Instance);
        var http = NewHttpClient(baseAddress, options.Handler);

        IKeyStore? keys = options.Keys;
        ECDsa? key = null;
        (long, ECDsa)? Identity()
        {
            var now = settings.Snapshot();
            if (now.DeviceId is not > 0 || string.IsNullOrEmpty(now.KeyType)) return null;
            keys ??= KeyStores.Create(now.KeyType, paths.Keys, loggers.CreateLogger("Itcc.Agent.Keys"));
            key ??= keys.LoadOrCreate();
            return (now.DeviceId.Value, key);
        }

        var api = new ApiClient(http, clock, Identity, loggers.CreateLogger<ApiClient>(), options.Retry);
        // One Windows Update search cache for the inventory's updates section and the wu.* tools.
        var updateAgent = options.Updates ?? (options.NoUpdateAgent ? null : UpdateAgents.ForThisMachine());
        var updatesLogger = loggers.CreateLogger("Itcc.Agent.Updates");
        var windowsUpdates = new UpdatesInventory(new UpdateSearchCache(updateAgent, clock, updatesLogger, options.UpdateSearch), options.Hotfixes ?? InventoryCollectors.Hotfixes);
        var inventory = new InventoryService(options.Collectors ?? InventoryCollectors.ForThisMachine(windowsUpdates), clock, loggers.CreateLogger<InventoryService>());
        var state = new StateFiles(paths.LastOkHeartbeatFile);
        var manifest = new ManifestSync(api, settings, paths.ManifestFile, clock, loggers.CreateLogger<ManifestSync>());
        var events = new AgentEvents(api, clock, loggers.CreateLogger<AgentEvents>());
        var updateEvents = new AgentUpdateEvents(paths, events, clock, loggers.CreateLogger<AgentUpdateEvents>());
        var heartbeat = new Heartbeat(api, settings, inventory, options.Status ?? InventoryCollectors.StatusForThisMachine(), state, manifest, clock,
            loggers.CreateLogger<Heartbeat>(), options.Delay, updateEvents.ReportAsync);
        var journal = new JsonFileJournal(paths.Journal, clock);
        var runnerLogger = loggers.CreateLogger<ToolRunner>();
        var tools = new ToolStore(paths.Tools, async (name, version, ct) =>
        {
            var r = await api.GetToolScriptAsync(name, version, ct);
            return new ToolDownload(r.Status, r.Body, r.Sha256Header, r.Error?.Code);
        }, runnerLogger);
        var hub = new HelperHub();
        var staffTokens = new StaffTokens(api, () => http.BaseAddress!, loggers.CreateLogger<StaffTokens>());
        HelperHelloContext? Hello()
        {
            var now = settings.Snapshot();
            return now.DeviceId is > 0 ? new HelperHelloContext(http.BaseAddress!.GetLeftPart(UriPartial.Authority), now.DeviceId.Value, AgentInfo.Version) : null;
        }
        var monitor = new SessionMonitor(options.Sessions ?? UserSessionsFactory.ForThisMachine(), hub, Hello, staffTokens.AnswerAsync, events,
            new SessionMonitorOptions { HelperExe = HelperExe(paths), Every = options.SessionCheckEvery ?? TimeSpan.FromSeconds(10), Pipe = options.HelperPipe ?? new HelperPipeOptions() },
            clock, loggers);
        // 10 Dec 2026: ITCC Support, the user's switch (Sessions/SupportSwitch.cs); the heartbeat keeps the windows current.
        var support = new SupportSwitch(api, hub, loggers.CreateLogger<SupportSwitch>());
        monitor.Support = support.AnswerAsync;
        monitor.Cloud = new CloudJoin(api, settings, loggers.CreateLogger<CloudJoin>()).AnswerAsync;
        heartbeat.OnAnswer = a => support.FromHeartbeat(a.Support);
        var manifests = new ManifestStore(paths.ManifestFile, settings);
        var downloader = new ResumableDownloader(api, options.Delay ?? Task.Delay, runnerLogger)
        {
            MilestonesAbove = (options.RunnerSettings ?? new ToolRunnerSettings()).DownloadMilestonesAbove,
        };
        var packages = new PackageStore(paths.Packages, downloader);
        var updater = new AgentUpdater(paths, manifests, downloader, clock, loggers.CreateLogger<AgentUpdater>(), options.RunningVersion, manifest.RefreshAsync);
        var runner = new ToolRunner(api, journal, manifests, manifest.RefreshAsync, tools,
            options.ProcessRunner ?? ProcessRunners.ForThisMachine(), options.Probes ?? VerificationProbes.ForThisMachine(paths.Tmp, paths.ProgramDir),
            new NativeTools(inventory, clock, updater, new WindowsUpdateTools(updateAgent, windowsUpdates, updatesLogger)), paths.Tmp, clock, runnerLogger, options.Delay, options.RunnerSettings, hub, events,
            packages, (code, why) => options.RequestExit?.Invoke(code, why), options.Pwsh7Runner ?? ProcessRunners.Pwsh7ForThisMachine(paths.ProgramDir));
        var poller = new JobPoller(api, journal, settings, runner, clock, loggers.CreateLogger<JobPoller>(), options.Delay);
        return new AgentParts
        {
            Paths = paths, Settings = settings, Api = api, Clock = clock, Inventory = inventory, State = state, Manifest = manifest,
            Heartbeat = heartbeat, Poller = poller, Runner = runner, Tools = tools, Journal = journal, Http = http,
            Helpers = hub, Events = events, StaffTokens = staffTokens, Sessions = monitor, Support = support,
            Manifests = manifests, Packages = packages, Updater = updater, UpdateEvents = updateEvents, WindowsUpdates = windowsUpdates,
        };
    }

    public void Dispose() => Http.Dispose();
}
