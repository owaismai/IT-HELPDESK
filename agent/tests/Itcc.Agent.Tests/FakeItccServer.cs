// An in-process stand-in for the ITCC server's agent API (HttpListener on 127.0.0.1), following itcc/server/modules/
// devices, jobs and tools: enrol, signed heartbeat/inventory/manifest/jobs with the server's checks (signature, clock
// window, once-only nonce, retired = 410), the served tool scripts (X-ITCC-Sha256), job progress / log (256 KB limit) /
// result (idempotent per attempt: duplicate, 409 already_reported, 409 lease_lost), time and signing-key, and the routes
// task 1.1 adds to the contract: staff-token (a one-time self-service link) and events; own packages (task 0.5:
// GET /agent/v1/packages/:id, the manifest's packages list) and agent builds (task 0.6: GET /agent/v1/agent-builds/:version/:file,
// the manifest's agent entry), both with one-range Range requests and X-ITCC-Sha256, and connections that can be cut part
// way to test resuming. Every request is answered on its own task (as the real server does). Tests can override any answer
// and read every request.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Itcc.Shared;
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Tests;

public sealed record RecordedRequest(string Method, string Path, string Query, byte[] Body, string? DeviceHeader, string? Range = null)
{
    public string Text => Encoding.UTF8.GetString(Body);
    public JsonObject? Json => Body.Length == 0 ? null : JsonNode.Parse(Body)?.AsObject();
}

public sealed record FakeResponse(int Status, JsonNode? Json = null)
{
    /// <summary>A non-JSON body (a tool script), sent as text/plain; charset=utf-8.</summary>
    public byte[]? Raw { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    /// <summary>Send this many bytes of Raw (announcing the whole length) and then break the connection.</summary>
    public long? AbortAfter { get; init; }
    public string ContentType { get; init; } = "text/plain; charset=utf-8";
}

public sealed class FakeItccServer : IDisposable
{
    public sealed class Device
    {
        public required string PubkeyPem { get; init; }
        public string Status { get; set; } = DeviceStatuses.Pending;
    }

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly object _gate = new();
    private long _nextId = 1;

    public Uri BaseAddress { get; }
    public ConcurrentDictionary<long, Device> Devices { get; } = new();
    public ConcurrentDictionary<(long, string), string> InventoryHashes { get; } = new();
    public ConcurrentDictionary<(long, string), JsonObject> InventoryData { get; } = new();
    public HashSet<(long, string)> Nonces { get; } = [];
    public List<RecordedRequest> Requests { get; } = [];
    public List<string> Problems { get; } = [];

    public string Code { get; set; } = "ABCD-EFGH";
    public Func<long> Now { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public ECDsa SigningKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public string SigningKeyPem => SigningKey.ExportSubjectPublicKeyInfoPem();
    public string KeyId => ManifestVerifier.KeyIdOf(SigningKeyPem);
    public string ManifestAlg { get; set; } = "ES256";
    public long ManifestVersion { get; set; }
    public JsonObject? OfferedJob { get; set; }
    public bool ResultRouteExists { get; set; } = true;
    public List<(string JobId, JsonObject Body)> Results { get; } = [];
    public List<(string JobId, JsonObject Body)> Progress { get; } = [];
    public List<(string JobId, JsonObject Body)> Logs { get; } = [];
    /// <summary>Tool entries of the manifest (the server's shape: name, version as text, sha256, kind, run_as, ...).</summary>
    public JsonArray ManifestTools { get; } = [];
    /// <summary>Served scripts by (name, version).</summary>
    public ConcurrentDictionary<(string, string), byte[]> ToolScripts { get; } = new();
    /// <summary>When set, the X-ITCC-Sha256 header sent with every script instead of the real hash.</summary>
    public string? ScriptShaHeader { get; set; }
    /// <summary>The server has moved every job on: progress and result answer 409 lease_lost.</summary>
    public bool LeaseLost { get; set; }
    private readonly Dictionary<(string, int), string> _resultHashes = [];
    /// <summary>Bodies of POST /agent/v1/staff-token, and how it answers (default: 200 {url: &lt;base&gt;/&lt;page path&gt;?token=..., expires_at}).</summary>
    public List<JsonObject> StaffTokenRequests { get; } = [];
    public Func<JsonObject, FakeResponse>? StaffTokenAnswer { get; set; }
    /// <summary>Bodies of POST /agent/v1/support (10 Dec 2026), the switch it keeps (on/off), and an optional fixed answer. The heartbeat
    /// answer carries the same {support} once SupportInHeartbeat is set.</summary>
    public List<JsonObject> SupportRequests { get; } = [];
    /// <summary>Bodies of POST /agent/v1/cloud-request (10 Dec 2026) and an optional fixed answer (default 200).</summary>
    public List<JsonObject> CloudRequests { get; } = [];
    public Func<JsonObject, FakeResponse>? CloudAnswer { get; set; }
    public Func<JsonObject, FakeResponse>? SupportAnswer { get; set; }
    public bool SupportOn { get; set; }
    public string? SupportBy { get; set; }
    public bool SupportInHeartbeat { get; set; }

    private JsonObject SupportJson() => new()
    {
        ["on"] = SupportOn, ["since"] = SupportOn ? "2026-12-10T08:00:00Z" : null, ["until"] = SupportOn ? "2026-12-10T12:00:00Z" : null,
        ["by"] = SupportOn ? SupportBy : null, ["note"] = null, ["required"] = true,
    };
    /// <summary>Every event of POST /agent/v1/events, in order.</summary>
    public List<JsonObject> Events { get; } = [];
    /// <summary>Answer instead of the normal route when it returns non-null (after the request is recorded).</summary>
    public Func<RecordedRequest, FakeResponse?>? Override { get; set; }
    /// <summary>The manifest's packages entries ({id, sha256, size, filename, installer_type, test_only?}).</summary>
    public JsonArray ManifestPackages { get; } = [];
    /// <summary>The manifest's agent entry ({version, channel, files:[{name, sha256, size}]}), or none.</summary>
    public JsonObject? ManifestAgent { get; set; }
    /// <summary>Package files by catalogue item id (as text).</summary>
    public ConcurrentDictionary<string, byte[]> Packages { get; } = new();
    /// <summary>When set, the X-ITCC-Sha256 header of every package / agent build file instead of the real hash.</summary>
    public string? DownloadShaHeader { get; set; }
    /// <summary>Agent build files by (version, file name).</summary>
    public ConcurrentDictionary<(string, string), byte[]> AgentBuilds { get; } = new();
    /// <summary>Each package / agent build download takes the next number here (if any) and breaks the connection after that many bytes.</summary>
    public ConcurrentQueue<long> DownloadCuts { get; } = new();

    public FakeItccServer()
    {
        // A free port is probed, then bound by HttpListener; a test running in parallel can take it in between, so try again.
        for (var attempt = 1; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                _listener = listener;
                BaseAddress = new Uri($"http://127.0.0.1:{port}/");
                break;
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                try { listener.Close(); } catch (HttpListenerException) { }
            }
        }
        _loop = Task.Run(LoopAsync);
    }

    public IEnumerable<RecordedRequest> RequestsTo(string path)
    {
        lock (_gate) return Requests.Where(r => r.Path == path).ToList();
    }

    /// <summary>A copy of the progress bodies one job posted, in the order the server got them (safe while the agent still posts).</summary>
    public List<JsonObject> ProgressOf(string jobId)
    {
        lock (_gate) return Progress.Where(p => p.JobId == jobId).Select(p => p.Body).ToList();
    }

    /// <summary>What a job posted, in arrival order: "progress", "log", "result".</summary>
    public List<string> JobPostsInOrder(string jobId)
    {
        var prefix = $"/agent/v1/jobs/{jobId}/";
        lock (_gate) return Requests.Where(r => r.Method == "POST" && r.Path.StartsWith(prefix, StringComparison.Ordinal)).Select(r => r.Path[prefix.Length..]).ToList();
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (HttpListenerException) { return; }
            catch (ObjectDisposedException) { return; }
            // Each request is answered on its own task, as the real server (Node) does: a download being streamed must not hold
            // up the job progress the agent posts during it. One-at-a-time handling deadlocked on Windows (CI run 38049519345):
            // http.sys holds the server's write of the package until the agent reads it, the agent waits for its 25 % progress
            // POST first, and that POST waited for the download to be handled; it timed out after 60 s and was sent again, so the
            // server recorded 25 twice and the test took 2 minutes.
            var task = Task.Run(() => HandleSafelyAsync(ctx));
            lock (_gate) _inFlight.Add(task);
            _ = task.ContinueWith(t => { lock (_gate) _inFlight.Remove(t); }, TaskScheduler.Default);
        }
    }

    private readonly HashSet<Task> _inFlight = [];

    private async Task HandleSafelyAsync(HttpListenerContext ctx)
    {
        try { await HandleAsync(ctx); }
        catch (Exception e)
        {
            if (_stop.IsCancellationRequested) return;      // the listener closed under a request at the end of a test
            lock (_gate) Problems.Add(e.ToString());
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch (Exception) { }
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        using var ms = new MemoryStream();
        await ctx.Request.InputStream.CopyToAsync(ms);
        var url = ctx.Request.Url!;
        var req = new RecordedRequest(ctx.Request.HttpMethod, url.AbsolutePath, url.Query, ms.ToArray(), ctx.Request.Headers["ITCC-Device"], ctx.Request.Headers["Range"]);
        lock (_gate) Requests.Add(req);
        var answer = Override?.Invoke(req) ?? Route(req);
        ctx.Response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers ?? []) ctx.Response.Headers[name] = value;
        if (answer.Raw is not null)
        {
            ctx.Response.ContentType = answer.ContentType;
            ctx.Response.ContentLength64 = answer.Raw.Length;
            if (answer.AbortAfter is { } cut && cut < answer.Raw.Length)
            {
                await ctx.Response.OutputStream.WriteAsync(answer.Raw.AsMemory(0, (int)cut));
                await ctx.Response.OutputStream.FlushAsync();
                await Task.Delay(300);                      // let the client read what was sent before the connection breaks
                ctx.Response.Abort();                       // the client sees the body end early, as on a broken connection
                return;
            }
            await ctx.Response.OutputStream.WriteAsync(answer.Raw);
        }
        else if (answer.Json is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(answer.Json.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        ctx.Response.Close();
    }

    private static FakeResponse Error(int status, string code, long? now = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = code };
        if (now is not null) error["now"] = now;
        return new FakeResponse(status, new JsonObject { ["error"] = error });
    }

    private FakeResponse Route(RecordedRequest r)
    {
        switch (r.Method, r.Path)
        {
            case ("GET", "/agent/v1/time"):
                return new FakeResponse(200, new JsonObject { ["now"] = Now(), ["iso"] = DateTimeOffset.FromUnixTimeSeconds(Now()).ToString("yyyy-MM-ddTHH:mm:ssZ") });
            case ("GET", "/agent/v1/signing-key"):
                return new FakeResponse(200, new JsonObject { ["key_id"] = KeyId, ["public_key_pem"] = SigningKeyPem, ["alg"] = "ES256" });
            case ("POST", "/agent/v1/enrol"):
                return Enrol(r.Json!);
        }
        // Everything else is signed, checked in the server's order: header -> device -> clock -> signature -> nonce -> retired.
        var h = DevsigCheck.ParseHeader(r.DeviceHeader);
        if (h is null) return Error(401, "bad_signature");
        if (!Devices.TryGetValue(h.DeviceId, out var device)) return Error(401, "unknown_device");
        if (Math.Abs(Now() - h.Ts) > 300) return Error(401, "clock_skew", Now());
        if (!DevsigCheck.Verify(device.PubkeyPem, h, r.Method, r.Path, r.Body)) return Error(401, "bad_signature");
        lock (_gate) if (!Nonces.Add((h.DeviceId, h.Nonce))) return Error(401, "replay");
        if (device.Status == DeviceStatuses.Retired) return Error(410, "retired");

        if (r.Method == "POST" && r.Path == "/agent/v1/heartbeat") return Heartbeat(h.DeviceId, device, r.Json!);
        if (device.Status != DeviceStatuses.Active) return Error(403, "device_not_active");
        if (r.Method == "POST" && r.Path == "/agent/v1/inventory")
        {
            var body = r.Json!;
            var section = (string)body["section"]!;
            var data = body["data"]!.AsObject();
            if ((string)body["hash"]! != Sha256.OfCanonical(data)) lock (_gate) Problems.Add($"hash of {section} is not sha256(canonical(data))");
            InventoryHashes[(h.DeviceId, section)] = (string)body["hash"]!;
            InventoryData[(h.DeviceId, section)] = (JsonObject)data.DeepClone();
            return new FakeResponse(204);
        }
        if (r.Method == "GET" && r.Path == "/agent/v1/manifest")
        {
            JsonNode tools;
            lock (_gate) tools = ManifestTools.DeepClone();
            JsonNode packages;
            JsonNode? agent;
            lock (_gate) { packages = ManifestPackages.DeepClone(); agent = ManifestAgent?.DeepClone(); }
            var m = new JsonObject { ["version"] = ManifestVersion, ["generated_at"] = "2026-10-10T08:00:00Z", ["tools"] = tools, ["packages"] = packages };
            if (agent is not null) m["agent"] = agent;
            return new FakeResponse(200, ManifestVerifier.SignForTests(m, SigningKey, KeyId, ManifestAlg));
        }
        if (r.Method == "POST" && r.Path == "/agent/v1/staff-token")
        {
            var body = r.Json!;
            lock (_gate) StaffTokenRequests.Add(body);
            if (StaffTokenAnswer is not null) return StaffTokenAnswer(body);
            var path = (string?)body["page"] switch { "install" => "install", "device" => "devices/device.html", _ => "help" };
            return new FakeResponse(200, new JsonObject { ["url"] = $"{BaseAddress}{path}?token=t-{body["page"]}-{body["session_id"]}", ["expires_at"] = "2026-10-10T08:10:00Z" });
        }
        if (r.Method == "POST" && r.Path == "/agent/v1/cloud-request")
        {
            var body = r.Json!;
            lock (_gate) CloudRequests.Add(body);
            return CloudAnswer?.Invoke(body) ?? new FakeResponse(200, new JsonObject { ["ok"] = true, ["cloud"] = true, ["device_status"] = "pending" });
        }
        if (r.Method == "POST" && r.Path == "/agent/v1/support")
        {
            var body = r.Json!;
            lock (_gate) SupportRequests.Add(body);
            if (SupportAnswer is not null) return SupportAnswer(body);
            switch ((string?)body["action"])
            {
                case "on": SupportOn = true; SupportBy = (string?)body["display_name"] ?? (string?)body["username"]; break;
                case "off": SupportOn = false; break;
            }
            return new FakeResponse(200, SupportJson());
        }
        if (r.Method == "POST" && r.Path == "/agent/v1/events")
        {
            lock (_gate)
            {
                foreach (var e in r.Json!["events"]!.AsArray()) Events.Add(e!.AsObject().DeepClone().AsObject());
            }
            return new FakeResponse(204);
        }
        if (r.Method == "GET" && r.Path == "/agent/v1/jobs/next")
            return OfferedJob is null ? new FakeResponse(204) : new FakeResponse(200, new JsonObject { ["job"] = OfferedJob.DeepClone() });
        if (r.Method == "GET" && r.Path.StartsWith("/agent/v1/packages/", StringComparison.Ordinal))
        {
            var id = r.Path["/agent/v1/packages/".Length..];
            return Packages.TryGetValue(id, out var file) ? Download(r, file) : Error(404, "not_found");
        }
        if (r.Method == "GET" && r.Path.StartsWith("/agent/v1/agent-builds/", StringComparison.Ordinal))
        {
            var parts = r.Path["/agent/v1/agent-builds/".Length..].Split('/');
            if (parts.Length != 2 || !AgentBuilds.TryGetValue((Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1])), out var file)) return Error(404, "not_found");
            return Download(r, file);
        }
        if (r.Method == "GET" && r.Path.StartsWith("/agent/v1/tools/", StringComparison.Ordinal))
        {
            var parts = r.Path["/agent/v1/tools/".Length..].Split('/');
            if (parts.Length != 2 || !ToolScripts.TryGetValue((Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1])), out var script)) return Error(404, "not_found");
            return new FakeResponse(200) { Raw = script, Headers = new() { ["X-ITCC-Sha256"] = ScriptShaHeader ?? Sha256.Hex(script) } };
        }
        if (r.Method == "POST" && r.Path.StartsWith("/agent/v1/jobs/", StringComparison.Ordinal))
        {
            var rest = r.Path["/agent/v1/jobs/".Length..].Split('/');
            if (rest.Length != 2) return Error(404, "not_found");
            var (id, what, body) = (rest[0], rest[1], r.Json!);
            switch (what)
            {
                case "progress":
                    lock (_gate) Progress.Add((id, body));
                    return LeaseLost ? Error(409, "lease_lost") : new FakeResponse(204);
                case "log":
                    var bytes = Encoding.UTF8.GetByteCount((string?)body["stdout"] ?? "") + Encoding.UTF8.GetByteCount((string?)body["stderr"] ?? "");
                    if (bytes > 256 * 1024) return Error(413, "too_large");
                    lock (_gate) Logs.Add((id, body));
                    return new FakeResponse(204);
                case "result":
                    if (!ResultRouteExists) return Error(404, "not_found");
                    var hash = Sha256.OfCanonical(body);
                    lock (_gate)
                    {
                        var key = (id, (int)body["attempt"]!);
                        if (_resultHashes.TryGetValue(key, out var before))
                            return before == hash ? new FakeResponse(200, new JsonObject { ["accepted"] = true, ["duplicate"] = true }) : Error(409, "already_reported");
                        if (LeaseLost) return Error(409, "lease_lost");
                        _resultHashes[key] = hash;
                        Results.Add((id, body));
                    }
                    return new FakeResponse(200, new JsonObject { ["accepted"] = true });
            }
        }
        return Error(404, "not_found");
    }

    /// <summary>The server's package answer (modules/catalogue): whole file, or one "bytes=N-" range as 206; 416 past the end.</summary>
    private FakeResponse Download(RecordedRequest r, byte[] file)
    {
        var headers = new Dictionary<string, string> { ["X-ITCC-Sha256"] = DownloadShaHeader ?? Sha256.Hex(file), ["Accept-Ranges"] = "bytes" };
        long start = 0;
        var status = 200;
        if (r.Range is { } range && range.StartsWith("bytes=", StringComparison.Ordinal) && range.EndsWith('-'))
        {
            start = long.Parse(range[6..^1], System.Globalization.CultureInfo.InvariantCulture);
            if (start >= file.Length) return new FakeResponse(416, new JsonObject { ["error"] = new JsonObject { ["code"] = "range_not_satisfiable", ["message"] = "past the end" } });
            status = 206;
            headers["Content-Range"] = $"bytes {start}-{file.Length - 1}/{file.Length}";
        }
        long? cut = DownloadCuts.TryDequeue(out var c) ? c : null;
        return new FakeResponse(status) { Raw = file[(int)start..], Headers = headers, AbortAfter = cut, ContentType = "application/octet-stream" };
    }

    private FakeResponse Enrol(JsonObject body)
    {
        var code = ((string?)body["code"] ?? "").ToUpperInvariant().Replace("-", "").Replace(" ", "");
        if (code != Code.Replace("-", "")) return Error(403, "code_invalid");
        foreach (var field in new[] { "hostname", "bios_serial", "macs", "os", "agent_version", "pubkey_pem", "key_type" })
            if (!body.ContainsKey(field)) return Error(400, "invalid_body");
        using (var k = ECDsa.Create())
        {
            k.ImportFromPem((string)body["pubkey_pem"]!);
            if (k.KeySize != 256) return Error(400, "invalid_key");
        }
        long id;
        lock (_gate) id = _nextId++;
        Devices[id] = new Device { PubkeyPem = (string)body["pubkey_pem"]! };
        return new FakeResponse(202, new JsonObject { ["device_id"] = id, ["device_status"] = "pending", ["poll_after_s"] = 60 });
    }

    private FakeResponse Heartbeat(long id, Device device, JsonObject body)
    {
        var want = new JsonArray();
        if (device.Status == DeviceStatuses.Active)
        {
            var told = body["inventory_hashes"] as JsonObject ?? new JsonObject();
            foreach (var s in InventorySections.All)
            {
                var have = InventoryHashes.GetValueOrDefault((id, s));
                if (have is null || (string?)told[s] != have) want.Add(s);
            }
        }
        return new FakeResponse(200, new JsonObject
        {
            ["device_status"] = device.Status,
            ["want_sections"] = want,
            ["config"] = new JsonObject { ["poll_wait_s"] = 25, ["heartbeat_s"] = 60 },
            ["manifest_version"] = ManifestVersion,
            ["support"] = SupportInHeartbeat ? SupportJson() : null,
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        // The managed HttpListener on Linux can throw "Address already in use" from Close() while other tests bind ports.
        try { _listener.Stop(); _listener.Close(); } catch (Exception e) when (e is ObjectDisposedException or HttpListenerException) { }
        try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        Task[] pending;
        lock (_gate) pending = [.. _inFlight];
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        SigningKey.Dispose();
    }
}
