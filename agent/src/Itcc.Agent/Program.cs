// itcc-agent.exe entry point. Commands: run (the service; the default), enrol (also --from-msi: the code in the MSI's name), status, inventory, version, and for a
// technician on the test PC: run-tool (one manifest tool without a job), verify (one verification rule) and update-check
// (the agent build the signed manifest offers vs this one), key-selftest (make, use and delete a test device key in the TPM
// or with DPAPI); set-current is the installer's (MSI) step.
// Exit codes: 0 done, 1 error, 2 wrong usage or refused by the server.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Agent.Keys;
using Itcc.Agent.Runtime;
using Itcc.Agent.Tools.Verification;
using Itcc.Shared.Config;
using Itcc.Shared.Journal;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent;

public static class Program
{
    private static readonly HashSet<string> Options = ["code", "server", "env", "data-dir", "program-dir", "expect-key-id", "section",
        "name", "version", "params", "params-file", "rule", "rule-file", "key", "from-msi", "pc-name", "person", "company", "contact", "note"];
    private static readonly HashSet<string> Flags = ["insecure-dev-key", "help", "offline", "request", "cloud"];

    private const string Usage = """
        ITCC Agent (GOLDNET IT Control Centre)
          itcc-agent run                         run the agent (what ITCC Host starts; also the default)
          itcc-agent enrol --code XXXX-XXXX --server https://itcc.example [--env prod|staging|dev]
                           [--key tpm|dpapi] [--insecure-dev-key] [--expect-key-id <id>]
                                                 --key tpm keeps the device key in the TPM (non-exportable), falling back
                                                 to DPAPI when this PC has no usable TPM; the default is DPAPI
          itcc-agent enrol --from-msi <path to the .msi> [--env ...]
                                                 the MSI's step: takes the server and code from a file name like
                                                 ITCC-Setup-0.4.0_itcc.example_ABCD-EFGH.msi (ITCC's Add PC download link);
                                                 a name without them = not enrolled, exit 0 (run enrol later)
          itcc-agent enrol --request --server https://itcc.example [--cloud] [--pc-name ..] [--person ..] [--company ..]
                           [--contact ..] [--note ..]
                                                 no code (the Mikroserv IT Support setup): the PC asks to be added and stays
                                                 pending until a technician approves it; --cloud = add it to Mikroserv cloud
                                                 (the owners are told), without = local only
          itcc-agent status                      show enrolment, the device key, last heartbeat and journal
          itcc-agent inventory [--section os]    print what the agent would report, as JSON
          itcc-agent run-tool --name diag.services --version 1 [--params '{"services":["Spooler"]}' | --params-file f.json] [--offline]
                                                 run one tool of the signed manifest now, without a job (prints the result JSON;
                                                 nothing is sent to the server; --offline = only the stored manifest and scripts)
          itcc-agent verify --rule '{"kind":"service_state","service":"Spooler","state":"Running"}' | --rule-file f.json
                                                 evaluate one verification rule on this PC (prints {ok, detail})
          itcc-agent update-check [--offline]    the agent build the signed manifest offers vs this one, and the host's
                                                 current / pending / last rollback (prints JSON; changes nothing)
          itcc-agent set-current [--version 0.4.0]  make that version (default: this agent's) the one ITCC Host runs
                                                 (versions\current.json; the MSI installer's step; drops a pending.json)
          itcc-agent key-selftest --key tpm|dpapi  make a test key, sign and verify with it, delete it (exit 0 also when
                                                 this PC has no TPM: it says so; 1 = the key store does not work)
          itcc-agent version
        Common: --data-dir <folder> (default C:\ProgramData\ITCC, or $ITCC_DATA_DIR), --program-dir <folder>
        """;

    public static async Task<int> Main(string[] args)
    {
        CommandLine cl;
        try
        {
            cl = CommandLine.Parse(args, Options, Flags);
        }
        catch (ArgumentException e)
        {
            await Console.Error.WriteLineAsync($"{e.Message}\n\n{Usage}");
            return 2;
        }
        if (cl.Has("help") || cl.Command is "help" or "-h" or "/?")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var paths = AgentPaths.Default(cl.Get("data-dir"), cl.Get("program-dir"));
        try
        {
            return cl.Command switch
            {
                "run" => await RunAsync(paths),
                "enrol" or "enroll" => await EnrolAsync(cl, paths),
                "status" => Status(paths),
                "inventory" => Inventory(cl),
                "version" => Version(),
                "run-tool" => await RunToolAsync(cl, paths),
                "verify" => Verify(cl, paths),
                "update-check" => await UpdateCheckAsync(cl, paths),
                "set-current" => SetCurrent(cl, paths),
                "key-selftest" => KeySelfTest(cl),
                _ => Fail($"unknown command '{cl.Command}'\n\n{Usage}", 2),
            };
        }
        catch (ArgumentException e)
        {
            return Fail(e.Message, 2);
        }
    }

    private static int Fail(string message, int code)
    {
        Console.Error.WriteLine(message);
        return code;
    }

    private static int Version()
    {
        Console.WriteLine($"itcc-agent {AgentInfo.Version}");
        return 0;
    }

    /// <summary>Logs for the CLI commands go to stderr, so stdout carries only the answer (device_id=..., the inventory JSON).</summary>
    private static ILoggerFactory ConsoleLoggers() => LoggerFactory.Create(b =>
    {
        b.SetMinimumLevel(LogLevel.Information);
        b.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; });
        b.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    });

    // ---- run -------------------------------------------------------------------------------------------------------------
    private static async Task<int> RunAsync(AgentPaths paths)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory, DisableDefaults = false });
        builder.Services.AddWindowsService(o => o.ServiceName = "ITCC Agent");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; });
        builder.Services.AddSingleton(paths);
        builder.Services.AddHostedService(sp => new AgentRuntime(paths, sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<IHostApplicationLifetime>()));
        using var host = builder.Build();
        await host.RunAsync();
        return Environment.ExitCode;
    }

    // ---- enrol -----------------------------------------------------------------------------------------------------------
    private static async Task<int> EnrolAsync(CommandLine cl, AgentPaths paths)
    {
        string? code = null;
        string? serverFromName = null;
        EnrolAsk? ask = null;
        if (cl.Has("request"))
        {
            if (cl.Has("code") || cl.Has("from-msi")) return Fail("--request takes no --code or --from-msi", 2);
            ask = new EnrolAsk { Name = Blank(cl.Get("pc-name")), Person = Blank(cl.Get("person")), Company = Blank(cl.Get("company")),
                Contact = Blank(cl.Get("contact")), Note = Blank(cl.Get("note")), Cloud = cl.Has("cloud") };
        }
        else if (!cl.Has("code") && cl.Get("from-msi") is { } msiPath)
        {
            // The MSI passes its own path ([OriginalDatabase]) when it was given no ITCC_CODE: a download from ITCC's Add PC link
            // names the server and the code; any other name installs the agent without enrolling it, as before.
            if (MsiFileName.Parse(msiPath) is not { } fromName)
            {
                Console.WriteLine("No enrolment code in the installer's file name: the agent is installed but not enrolled. Run itcc-agent enrol --code ... later.");
                return 0;
            }
            (serverFromName, code) = fromName;
            Console.WriteLine($"Enrolment code and server taken from the installer's file name ({serverFromName}).");
        }
        else code = cl.Require("code");
        var env = cl.Get("env") ?? "prod";
        if (env is not ("prod" or "staging" or "dev")) return Fail("--env must be prod, staging or dev", 2);
        paths.EnsureDataFolders();
        var settings = new SettingsStore(paths.SettingsFile);
        var current = settings.Snapshot();
        KeyStores.Choice choice;
        try
        {
            choice = KeyStores.Choose(cl.Get("key"), cl.Has("insecure-dev-key"), current.KeyType, current.IsEnrolled ? current.KeyType : null,
                OperatingSystem.IsWindows(), () => OperatingSystem.IsWindows() ? TpmKeyStore.ProviderAvailable() : (false, "not Windows"));
        }
        catch (PlatformNotSupportedException e)
        {
            return Fail(e.Message, 2);
        }
        var keyType = choice.KeyType;
        var server = cl.Get("server") ?? serverFromName ?? settings.Snapshot().ServerUrl;
        if (string.IsNullOrEmpty(server)) return Fail("--server is required", 2);
        var origin = ApiClient.CheckServerUrl(server, env);
        var before = settings.Snapshot();
        settings.Update(s =>
        {
            s.ServerUrl = origin.ToString().TrimEnd('/');
            s.Env = env;
            s.DataDir = paths.DataDir;
            s.ProgramDir = paths.ProgramDir;
            // A different server means a different signing key: forget the old pin.
            if (before.ServerUrl != s.ServerUrl) { s.SigningKeyId = null; s.SigningKeyPem = null; s.ManifestVersion = null; }
        });

        using var loggers = ConsoleLoggers();
        var logger = loggers.CreateLogger("enrol");
        logger.LogInformation("Device key: {KeyType} ({Reason})", keyType, choice.Reason);
        Console.WriteLine($"key_type={keyType} ({choice.Reason})");
        var keys = KeyStores.Create(keyType, paths.Keys, loggers.CreateLogger("Itcc.Agent.Keys"));
        using var http = AgentParts.NewHttpClient(origin);
        var api = new ApiClient(http, new Itcc.Shared.ServerAdjustedClock(Itcc.Shared.SystemClock.Instance), () => null, loggers.CreateLogger<ApiClient>(), RetryOptions.Limited(4));
        var enrolment = new Enrolment(api, settings, keys, InventoryCollectors.IdentityForThisMachine(), logger);
        try
        {
            var outcome = await enrolment.RunAsync(code, ask, cl.Get("expect-key-id"), CancellationToken.None);
            Console.WriteLine($"device_id={outcome.DeviceId}");
            Console.WriteLine($"status={outcome.Status}");
            Console.WriteLine(outcome.Status == DeviceStatuses.Pending
                ? ask is null ? "Enrolled. A technician must now approve this PC in ITCC (Manage computers)."
                    : ask.Cloud ? "Asked to be added to Mikroserv cloud. It works once a technician approves it."
                    : "Registered for local use. A technician approves it from the app on this PC."
                : "Enrolled and already approved.");
            if (!outcome.SigningKeyPinned) Console.WriteLine("Note: the server's manifest signing key is not pinned yet; the agent pins it on first contact.");
            return 0;
        }
        catch (InvalidOperationException e)
        {
            return Fail(e.Message, 2);
        }
        catch (Exception e) when (e is ApiException or ServerUnavailableException)
        {
            return Fail($"Enrolment failed: {e.Message}", 1);
        }
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    // ---- status ----------------------------------------------------------------------------------------------------------
    private static int Status(AgentPaths paths)
    {
        var s = SettingsStore.Load(paths.SettingsFile);
        var last = new StateFiles(paths.LastOkHeartbeatFile).ReadLastOkHeartbeat();
        var journal = Directory.Exists(paths.Journal) ? new JsonFileJournal(paths.Journal).All() : [];
        var keyFile = Path.Combine(paths.Keys, "device.key");
        // The device key, checked now (opened, never made): a key that cannot be opened stops the agent from talking to the server.
        string? keyError = null;
        if (s?.IsEnrolled == true && s.KeyType is { } type)
        {
            try { keyError = KeyStores.Check(KeyStores.Create(type, paths.Keys, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)); }
            catch (Exception e) when (e is PlatformNotSupportedException or ArgumentException) { keyError = e.Message; }
        }
        var keyAtStart = StateFiles.ReadKeyProblem(paths.KeyStatusFile);
        var sast = TimeSpan.FromHours(2);
        var o = new JsonObject
        {
            ["agent_version"] = AgentInfo.Version,
            ["data_dir"] = paths.DataDir,
            ["enrolled"] = s?.IsEnrolled ?? false,
            ["device_id"] = s?.DeviceId,
            ["device_status"] = s?.DeviceStatus,
            ["server_url"] = s?.ServerUrl,
            ["env"] = s?.Env,
            ["key_type"] = s?.KeyType,
            ["key_file_present"] = File.Exists(keyFile),
            ["key_ok"] = s?.IsEnrolled == true ? keyError is null : null,
            ["key_error"] = keyError,
            ["key_error_at_agent_start"] = keyAtStart,
            ["signing_key_id"] = s?.SigningKeyId,
            ["manifest_version"] = s?.ManifestVersion,
            ["heartbeat_s"] = s?.HeartbeatS,
            ["poll_wait_s"] = s?.PollWaitS,
            ["last_ok_heartbeat_utc"] = last?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["last_ok_heartbeat_sast"] = last?.ToOffset(sast).ToString("yyyy-MM-dd HH:mm:ss 'SAST'", CultureInfo.InvariantCulture),
            ["journal"] = new JsonObject
            {
                ["jobs"] = journal.Count,
                ["unreported"] = journal.Count(e => JournalStates.IsTerminal(e.State) && !e.Reported),
                ["open"] = journal.Count(e => !JournalStates.IsTerminal(e.State)),
            },
        };
        Console.WriteLine(o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    // ---- run-tool --------------------------------------------------------------------------------------------------------
    private static async Task<int> RunToolAsync(CommandLine cl, AgentPaths paths)
    {
        var name = cl.Require("name");
        var version = cl.Require("version");
        var parameters = ReadJsonObject(cl, "params", "params-file") ?? new JsonObject();
        var settings = new SettingsStore(paths.SettingsFile);
        if (!settings.Snapshot().IsEnrolled)
            return Fail("This PC is not enrolled: run-tool needs the server key pinned at enrolment and the signed manifest.", 2);
        paths.EnsureDataFolders();
        using var loggers = ConsoleLoggers();
        using var parts = AgentParts.Create(paths, settings, loggers, new AgentPartsOptions { Retry = RetryOptions.Limited(3) });
        var result = await parts.Runner.RunLocalAsync(name, version, parameters, online: !cl.Has("offline"), CancellationToken.None);
        Console.WriteLine(result.ToJsonString(PrettyJson));
        var verified = result["verify"] is not JsonObject v || (v["ok"] is JsonValue ok && ok.GetValueKind() == JsonValueKind.True);
        return (string?)result["status"] == "succeeded" && verified ? 0 : 1;
    }

    // ---- update-check ----------------------------------------------------------------------------------------------------
    private static async Task<int> UpdateCheckAsync(CommandLine cl, AgentPaths paths)
    {
        var settings = new SettingsStore(paths.SettingsFile);
        using var loggers = ConsoleLoggers();
        JsonObject described;
        if (settings.Snapshot().IsEnrolled)
        {
            using var parts = AgentParts.Create(paths, settings, loggers, new AgentPartsOptions { Retry = RetryOptions.Limited(3) });
            string? refreshNote = null;
            if (!cl.Has("offline") && !await parts.Manifest.RefreshAsync(CancellationToken.None)) refreshNote = $"manifest not refreshed: {parts.Manifest.LastError}";
            described = parts.Updater.Describe();
            if (refreshNote is not null) described["note"] = refreshNote;
        }
        else
        {
            var store = new Itcc.Agent.Tools.ManifestStore(paths.ManifestFile, settings);
            described = new AgentUpdater(paths, store, null, Itcc.Shared.SystemClock.Instance, loggers.CreateLogger<AgentUpdater>()).Describe();
            described["note"] = "this PC is not enrolled: only the files on disk were read";
        }
        Console.WriteLine(described.ToJsonString(PrettyJson));
        return 0;
    }

    // ---- set-current (the MSI installer's step) ---------------------------------------------------------------------------
    private static int SetCurrent(CommandLine cl, AgentPaths paths)
    {
        // The MSI passes its version folder's name (--version); by hand it is this agent's own version.
        var version = cl.Get("version") ?? AgentInfo.Version;
        if (!AgentUpdater.IsPlainVersion(version)) return Fail($"--version '{version}' is not a plain version", 2);
        var exe = Path.Combine(paths.Versions, version, OperatingSystem.IsWindows() ? AgentUpdater.AgentExe : "itcc-agent");
        if (OperatingSystem.IsWindows() && !File.Exists(exe)) return Fail($"{exe} is missing: ITCC Host would have nothing to run; current.json not changed", 1);
        var file = AgentUpdater.WriteCurrent(paths, version);
        Console.WriteLine($"current={version} ({file})");
        return 0;
    }

    // ---- key-selftest ----------------------------------------------------------------------------------------------------
    /// <summary>
    /// Makes a test key in the chosen store (never the device key), signs a message, verifies it against the exported public
    /// PEM and deletes the key. A PC (or CI runner) without a usable TPM is told so and exits 0; a store that makes keys but
    /// cannot sign or verify exits 1.
    /// </summary>
    private static int KeySelfTest(CommandLine cl)
    {
        var type = cl.Get("key") ?? KeyStores.Tpm;
        if (type is not (KeyStores.Tpm or KeyStores.Dpapi)) return Fail("--key must be tpm or dpapi", 2);
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine($"{type} key store: not available (this is not Windows); nothing tested");
            return 0;
        }
        var dir = Path.Combine(Path.GetTempPath(), "itcc-key-selftest-" + Guid.NewGuid().ToString("N"));
        IKeyStore store = type == KeyStores.Tpm
            ? new TpmKeyStore(dir, "GOLDNET-ITCC-selftest-" + Guid.NewGuid().ToString("N"))
            : new DpapiKeyStore(dir);
        try
        {
            System.Security.Cryptography.ECDsa key;
            try
            {
                key = store.LoadOrCreate();
            }
            catch (System.Security.Cryptography.CryptographicException e) when (type == KeyStores.Tpm)
            {
                Console.WriteLine($"TPM provider unavailable on this runner: {e.Message.Trim()} (0x{e.HResult:X8}); no TPM key could be made, nothing else tested");
                return 0;
            }
            var pem = store.PublicKeyPem();
            var message = System.Text.Encoding.UTF8.GetBytes("ITCC key self-test " + DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var sig = key.SignData(message, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            using var pub = System.Security.Cryptography.ECDsa.Create();
            pub.ImportFromPem(pem);
            var ok = pub.VerifyData(message, sig, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var tampered = (byte[])message.Clone();
            tampered[0] ^= 1;
            var rejects = !pub.VerifyData(tampered, sig, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var exportBlocked = type != KeyStores.Tpm || PrivateExportRefused(key);
            store.Delete();
            var gone = !store.Exists();
            Console.WriteLine(new JsonObject
            {
                ["key_type"] = type,
                ["key_size"] = key.KeySize,
                ["public_key_pem_starts"] = pem.Split('\n')[0],
                ["signature_verifies"] = ok,
                ["tampered_message_rejected"] = rejects,
                ["private_key_export_refused"] = type == KeyStores.Tpm ? exportBlocked : null,
                ["deleted"] = gone,
            }.ToJsonString(PrettyJson));
            if (ok && rejects && exportBlocked && gone)
            {
                Console.WriteLine($"{type} key store works: key made, signed, verified and deleted");
                return 0;
            }
            Console.Error.WriteLine($"{type} key store self-test FAILED");
            return 1;
        }
        finally
        {
            try { if (store.Exists()) store.Delete(); } catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or IOException) { }
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>True when the private key cannot be read out (the TPM key's export policy is none).</summary>
    private static bool PrivateExportRefused(System.Security.Cryptography.ECDsa key)
    {
        try
        {
            key.ExportParameters(includePrivateParameters: true);
            return false;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return true;
        }
    }

    // ---- verify ----------------------------------------------------------------------------------------------------------
    private static int Verify(CommandLine cl, AgentPaths paths)
    {
        var rule = ReadJsonObject(cl, "rule", "rule-file") ?? throw new ArgumentException("--rule or --rule-file is required");
        if (Verifier.ChecksNothing(rule))
        {
            Console.WriteLine(new JsonObject { ["ok"] = null, ["detail"] = "kind none checks nothing (a job with it ends Succeeded, not Verified)" }.ToJsonString(PrettyJson));
            return 0;
        }
        Directory.CreateDirectory(paths.Tmp);
        var outcome = Verifier.Evaluate(rule, VerificationProbes.ForThisMachine(paths.Tmp, paths.ProgramDir));
        Console.WriteLine(outcome.ToJson().ToJsonString(PrettyJson));
        return outcome.Ok ? 0 : 1;
    }

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A JSON object from --<paramref name="option"/> text or --<paramref name="fileOption"/> (a file); null when neither is given.</summary>
    private static JsonObject? ReadJsonObject(CommandLine cl, string option, string fileOption)
    {
        var text = cl.Get(option) ?? (cl.Get(fileOption) is { } file ? File.ReadAllText(file) : null);
        if (text is null) return null;
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException($"--{option} must be a JSON object");
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"--{option} is not valid JSON: {e.Message}");
        }
    }

    // ---- inventory -------------------------------------------------------------------------------------------------------
    private static int Inventory(CommandLine cl)
    {
        using var loggers = ConsoleLoggers();
        var only = cl.Get("section");
        if (only is not null && !InventorySections.All.Contains(only)) return Fail($"--section must be one of {string.Join(", ", InventorySections.All)}", 2);
        // Waits for the Windows Update search (at most 10 minutes) so the updates section shows what the service would send.
        var collectors = InventoryCollectors.ForThisMachine(waitForUpdateSearch: true).Where(c => only is null || c.Section == only).ToList();
        var service = new InventoryService(collectors, Itcc.Shared.SystemClock.Instance, loggers.CreateLogger<InventoryService>());
        var sections = service.CollectAll(CancellationToken.None);
        var o = new JsonObject
        {
            ["agent_version"] = AgentInfo.Version,
            ["collected_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["status"] = JsonSerializer.SerializeToNode(InventoryCollectors.StatusForThisMachine().Current(), ProtocolJson.Default.HeartbeatStatus),
        };
        var all = new JsonObject();
        foreach (var name in InventorySections.All)
        {
            if (only is not null && name != only) continue;
            all[name] = sections.TryGetValue(name, out var sec)
                ? new JsonObject { ["hash"] = sec.Hash, ["data"] = sec.Data.DeepClone() }
                : NotMeasured.Because("the collector returned nothing (section not sent)");
        }
        o["sections"] = all;
        Console.WriteLine(o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }
}
