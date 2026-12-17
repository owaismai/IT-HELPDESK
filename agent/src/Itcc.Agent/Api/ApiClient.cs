// The agent's HTTP client for the server's /agent/v1 API: signs every request (devsig.js format) with the device key,
// retries network errors and 5xx answers with backoff, fixes its clock after a clock_skew answer, retries a replayed
// nonce with a new one, and stops for good on 410 retired. Enrolment is the only unsigned call.
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Itcc.Shared;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Api;

public sealed record ApiResult(int Status, byte[] Body, ErrorBody? Error)
{
    public bool IsSuccess => Status is >= 200 and < 300;
    /// <summary>The X-ITCC-Sha256 header (tool script, package and agent build downloads), when the server sent one.</summary>
    public string? Sha256Header { get; init; }
    /// <summary>Streamed downloads: bytes written to the target (the body is not kept in <see cref="Body"/>).</summary>
    public long Written { get; init; }
    /// <summary>Streamed downloads: the target refused the answer (its headers) before anything was written.</summary>
    public bool Refused { get; init; }
    /// <summary>Streamed downloads: the body was longer than the caller allowed; reading stopped there.</summary>
    public bool TooLarge { get; init; }
}

/// <summary>What a streamed download's answer says before its body: status, X-ITCC-Sha256, Content-Range start / total, length.</summary>
public sealed record DownloadHeaders(int Status, string? Sha256Header, long? RangeStart, long? TotalLength, long? ContentLength);

/// <summary>
/// Where a streamed download goes: <see cref="Open"/> sees the answer's headers and returns the stream to write the body to,
/// or null to refuse it (nothing is read); <see cref="Written"/> is told the bytes written so far (it may throw to stop).
/// </summary>
public sealed class DownloadTarget
{
    public required Func<DownloadHeaders, Stream?> Open { get; init; }
    public Func<long, Task>? Written { get; init; }
    /// <summary>Most body bytes accepted from one answer; more = stop (ApiResult.TooLarge). <see cref="Open"/> may change it.</summary>
    public long MaxBytes { get; set; } = long.MaxValue;
    /// <summary>No byte for this long = the connection is treated as broken (TimeoutException), so the caller can resume.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed class RetryOptions
{
    /// <summary>Total tries for a network error / 5xx; null = keep trying until cancelled (the service loops).</summary>
    public int? MaxAttempts { get; init; }
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public Random Random { get; init; } = Random.Shared;
    /// <summary>Time limit for one request (the long poll adds its wait on top).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>True = a 429 answer is returned to the caller at once instead of retried (a person waits on it, e.g. a staff link).</summary>
    public bool ReturnRateLimited { get; init; }

    public static RetryOptions Forever => new();
    public static RetryOptions Limited(int attempts) => new() { MaxAttempts = attempts };
}

public sealed class ApiClient
{
    private readonly HttpClient _http;
    private readonly ServerAdjustedClock _clock;
    private readonly Func<(long DeviceId, ECDsa Key)?> _identity;
    private readonly ILogger _logger;
    private readonly RetryOptions _defaults;

    /// <param name="http">Client whose BaseAddress is the server's origin (e.g. https://itcc.vcom.co.za/).</param>
    /// <param name="identity">The enrolled device id and key, or null before enrolment (then only unsigned calls work).</param>
    public ApiClient(HttpClient http, ServerAdjustedClock clock, Func<(long DeviceId, ECDsa Key)?> identity, ILogger logger, RetryOptions? defaults = null)
    {
        if (http.BaseAddress is null) throw new ArgumentException("HttpClient needs a BaseAddress", nameof(http));
        _http = http;
        _http.Timeout = Timeout.InfiniteTimeSpan;       // each request gets its own limit
        _clock = clock;
        _identity = identity;
        _logger = logger;
        _defaults = defaults ?? RetryOptions.Forever;
    }

    public ServerAdjustedClock Clock => _clock;

    /// <summary>The server address must be https, except a loopback address or a dev environment.</summary>
    public static Uri CheckServerUrl(string url, string env)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException($"'{url}' is not an http(s) address");
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback && env != "dev")
            throw new ArgumentException($"'{url}' is not https; plain http is allowed only for a loopback address or --env dev");
        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query))
            throw new ArgumentException($"'{url}' must be the server's origin only (no path): the signature covers the path the server sees");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    // ---- typed calls ---------------------------------------------------------------------------------------------------

    public async Task<EnrolResponse> EnrolAsync(EnrolRequest body, CancellationToken ct, RetryOptions? retry = null)
    {
        var r = await SendAsync(HttpMethod.Post, "/agent/v1/enrol", Json(body, ProtocolJson.Default.EnrolRequest), signed: false, retry ?? RetryOptions.Limited(4), ct);
        if (r.Status != 202 && r.Status != 200) throw Refused(r, "enrolment");
        return Parse(r, ProtocolJson.Default.EnrolResponse);
    }

    public async Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest body, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Post, "/agent/v1/heartbeat", Json(body, ProtocolJson.Default.HeartbeatRequest), signed: true, null, ct);
        if (!r.IsSuccess) throw Refused(r, "heartbeat");
        return Parse(r, ProtocolJson.Default.HeartbeatResponse);
    }

    public async Task PostInventoryAsync(InventoryRequest body, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Post, "/agent/v1/inventory", Json(body, ProtocolJson.Default.InventoryRequest), signed: true, null, ct);
        if (!r.IsSuccess) throw Refused(r, $"inventory {body.Section}");
    }

    /// <summary>The next job, or null (204). Long poll: the server may hold the request for up to <paramref name="waitS"/> seconds.</summary>
    /// <param name="slots">How many jobs this agent runs at once (16 Dec 2026, JobLanes); 1 = say nothing (the server's one at a time).</param>
    public async Task<JobOffer?> NextJobAsync(int waitS, CancellationToken ct, int slots = 1)
    {
        var retry = new RetryOptions { MaxAttempts = _defaults.MaxAttempts, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(waitS + 35) };
        var r = await SendAsync(HttpMethod.Get, $"/agent/v1/jobs/next?wait={waitS}" + (slots > 1 ? $"&slots={slots}" : ""), null, signed: true, retry, ct);
        if (r.Status == 204) return null;
        if (!r.IsSuccess) throw Refused(r, "jobs/next");
        return Parse(r, ProtocolJson.Default.JobEnvelope).Job;
    }

    /// <summary>Sends a job result. Returns the answer so the caller can tell accepted / lease lost / no route apart.</summary>
    public Task<ApiResult> PostJobResultAsync(string jobId, JobResultRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/agent/v1/jobs/{Uri.EscapeDataString(jobId)}/result", Json(body, ProtocolJson.Default.JobResultRequest), signed: true, new RetryOptions { MaxAttempts = 3, Delay = _defaults.Delay, Random = _defaults.Random }, ct);

    /// <summary>
    /// Progress of a running job (best effort: a few tries, never blocks the job for long). <paramref name="once"/> = one try
    /// within 15 s (download milestones: a lost milestone is harmless, while a retry after a timeout could reach the server
    /// twice and a slow answer would hold up the download that waits for it).
    /// </summary>
    public Task<ApiResult> PostJobProgressAsync(string jobId, JobProgressRequest body, CancellationToken ct, bool once = false) =>
        SendAsync(HttpMethod.Post, $"/agent/v1/jobs/{Uri.EscapeDataString(jobId)}/progress", Json(body, ProtocolJson.Default.JobProgressRequest), signed: true,
            once
                ? new RetryOptions { MaxAttempts = 1, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(15) }
                : new RetryOptions { MaxAttempts = 2, Delay = _defaults.Delay, Random = _defaults.Random }, ct);

    /// <summary>stdout/stderr of one attempt. Written without escaping non-ASCII text, so a 256 KB log stays within the server's body limit.</summary>
    public Task<ApiResult> PostJobLogAsync(string jobId, JobLogRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/agent/v1/jobs/{Uri.EscapeDataString(jobId)}/log", JsonSerializer.SerializeToUtf8Bytes(body, RelaxedLog), signed: true, new RetryOptions { MaxAttempts = 3, Delay = _defaults.Delay, Random = _defaults.Random }, ct);

    private static readonly JsonTypeInfo<JobLogRequest> RelaxedLog = (JsonTypeInfo<JobLogRequest>)new JsonSerializerOptions(ProtocolJson.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = ProtocolJson.Default,
    }.GetTypeInfo(typeof(JobLogRequest));

    /// <summary>The served script of a tool (GET /agent/v1/tools/{name}/{version}); the caller checks its sha256 against the manifest.</summary>
    public Task<ApiResult> GetToolScriptAsync(string name, string version, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"/agent/v1/tools/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(version)}", null, signed: true, new RetryOptions { MaxAttempts = 3, Delay = _defaults.Delay, Random = _defaults.Random }, ct);

    /// <summary>
    /// A signed GET whose body is streamed into <paramref name="target"/> (packages, agent builds): Range "bytes=<paramref name="from"/>-"
    /// when resuming. Only one try per call for a network error / 5xx (ServerUnavailableException): the caller resumes from what it
    /// has; clock_skew and replay are still handled here.
    /// </summary>
    public Task<ApiResult> DownloadAsync(string pathAndQuery, long from, DownloadTarget target, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, pathAndQuery, null, signed: true,
            new RetryOptions { MaxAttempts = 1, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromHours(12) }, ct,
            request => { if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null); }, target);

    /// <summary>A one-time link to a self-service page for the signed-in user (POST /agent/v1/staff-token); the caller reads Status / Body.</summary>
    public Task<ApiResult> PostStaffTokenAsync(StaffTokenRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/agent/v1/staff-token", Json(body, ProtocolJson.Default.StaffTokenRequest), signed: true, new RetryOptions { MaxAttempts = 2, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(20), ReturnRateLimited = true }, ct);

    /// <summary>The ITCC Support switch (10 Dec 2026): POST /agent/v1/support, signed; 2 tries, 20 s each, a 429 is returned, not retried.</summary>
    public Task<ApiResult> PostSupportAsync(SupportRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/agent/v1/support", Json(body, ProtocolJson.Default.SupportRequest), signed: true, new RetryOptions { MaxAttempts = 2, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(20), ReturnRateLimited = true }, ct);

    /// <summary>10 Dec 2026: "Add this computer to Mikroserv cloud" (POST /agent/v1/cloud-request, signed); 2 tries, a 429 is returned.</summary>
    public Task<ApiResult> PostCloudRequestAsync(CloudRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/agent/v1/cloud-request", Json(body, ProtocolJson.Default.CloudRequest), signed: true, new RetryOptions { MaxAttempts = 2, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(20), ReturnRateLimited = true }, ct);

    /// <summary>Helper and consent events (POST /agent/v1/events), best effort: two tries.</summary>
    public Task<ApiResult> PostEventsAsync(AgentEventsRequest body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/agent/v1/events", Json(body, ProtocolJson.Default.AgentEventsRequest), signed: true, new RetryOptions { MaxAttempts = 2, Delay = _defaults.Delay, Random = _defaults.Random, RequestTimeout = TimeSpan.FromSeconds(20) }, ct);

    public async Task<System.Text.Json.Nodes.JsonObject> GetManifestAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "/agent/v1/manifest", null, signed: true, null, ct);
        if (!r.IsSuccess) throw Refused(r, "manifest");
        return Parse(r, ProtocolJson.Default.JsonObject);
    }

    public async Task<TimeResponse> GetTimeAsync(CancellationToken ct, RetryOptions? retry = null)
    {
        var r = await SendAsync(HttpMethod.Get, "/agent/v1/time", null, signed: false, retry ?? RetryOptions.Limited(2), ct);
        if (!r.IsSuccess) throw Refused(r, "time");
        return Parse(r, ProtocolJson.Default.TimeResponse);
    }

    public async Task<SigningKeyResponse> GetSigningKeyAsync(CancellationToken ct, RetryOptions? retry = null)
    {
        var r = await SendAsync(HttpMethod.Get, "/agent/v1/signing-key", null, signed: false, retry ?? RetryOptions.Limited(2), ct);
        if (!r.IsSuccess) throw Refused(r, "signing-key");
        return Parse(r, ProtocolJson.Default.SigningKeyResponse);
    }

    // ---- the one place requests are made --------------------------------------------------------------------------------

    public async Task<ApiResult> SendAsync(HttpMethod method, string pathAndQuery, byte[]? body, bool signed, RetryOptions? retry, CancellationToken ct,
        Action<HttpRequestMessage>? prepare = null, DownloadTarget? download = null)
    {
        retry ??= _defaults;
        var failures = 0;            // network errors / 5xx in a row
        var skewFixes = 0;
        var replays = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ApiResult result;
            try
            {
                result = await SendOnceAsync(method, pathAndQuery, body, signed, retry.RequestTimeout, ct, prepare, download);
            }
            catch (Exception e) when (e is HttpRequestException or TimeoutException or IOException && !ct.IsCancellationRequested)
            {
                failures++;
                if (retry.MaxAttempts is { } max && failures >= max)
                    throw new ServerUnavailableException($"{method} {RequestSigner.PathOnly(pathAndQuery)}: server unreachable after {failures} tries ({e.Message})", e);
                var wait = Backoff.Delay(failures, retry.Random);
                _logger.LogWarning("{Method} {Path}: {Error}; trying again in {Seconds:0} s", method, RequestSigner.PathOnly(pathAndQuery), e.Message, wait.TotalSeconds);
                await retry.Delay(wait, ct);
                continue;
            }

            if (result.Status == 410) throw new DeviceRetiredException();

            if (result.Status == 401 && result.Error?.Code == "clock_skew" && skewFixes < 2)
            {
                skewFixes++;
                await FixClockAsync(result.Error.Now, ct);
                continue;
            }
            if (result.Status == 401 && result.Error?.Code == "replay" && replays < 2)
            {
                replays++;                          // every try signs with a new nonce, so simply try again
                _logger.LogWarning("{Path}: the server saw this nonce already; signing again with a new one", RequestSigner.PathOnly(pathAndQuery));
                continue;
            }

            if (result.Status >= 500 || result.Status == 408 || (result.Status == 429 && !retry.ReturnRateLimited))
            {
                failures++;
                if (retry.MaxAttempts is { } max && failures >= max)
                    throw new ServerUnavailableException($"{method} {RequestSigner.PathOnly(pathAndQuery)}: server answered {result.Status} {failures} times");
                var wait = Backoff.Delay(failures, retry.Random);
                _logger.LogWarning("{Method} {Path}: server answered {Status}; trying again in {Seconds:0} s", method, RequestSigner.PathOnly(pathAndQuery), result.Status, wait.TotalSeconds);
                await retry.Delay(wait, ct);
                continue;
            }
            return result;
        }
    }

    private async Task<ApiResult> SendOnceAsync(HttpMethod method, string pathAndQuery, byte[]? body, bool signed, TimeSpan timeout, CancellationToken ct,
        Action<HttpRequestMessage>? prepare = null, DownloadTarget? download = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(_http.BaseAddress!, pathAndQuery));
        prepare?.Invoke(request);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("itcc-agent", AgentInfo.Version));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (signed)
        {
            var identity = _identity() ?? throw new InvalidOperationException("This PC is not enrolled yet: run itcc-agent enrol first.");
            var ts = _clock.UtcNow.ToUnixTimeSeconds();
            var header = RequestSigner.Sign(identity.Key, identity.DeviceId, method.Method, request.RequestUri!.AbsolutePath, body ?? [], ts);
            request.Headers.TryAddWithoutValidation(RequestSigner.HeaderName, header.Value);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var response = await _http.SendAsync(request, download is null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var sha = response.Headers.TryGetValues("X-ITCC-Sha256", out var values) ? values.FirstOrDefault() : null;
            if (download is not null && response.IsSuccessStatusCode) return await StreamBodyAsync(response, sha, download, timeoutCts.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            return new ApiResult((int)response.StatusCode, bytes, response.IsSuccessStatusCode ? null : ParseError(bytes)) { Sha256Header = sha };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"no answer within {timeout.TotalSeconds:0} s");
        }
    }

    /// <summary>Copies a download's body into the target the caller opens, with a stall timeout per read and a byte limit.</summary>
    private static async Task<ApiResult> StreamBodyAsync(HttpResponseMessage response, string? sha, DownloadTarget download, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var range = response.Content.Headers.ContentRange;
        var headers = new DownloadHeaders(status, sha, range?.From, range?.Length, response.Content.Headers.ContentLength);
        var target = download.Open(headers);
        if (target is null) return new ApiResult(status, [], null) { Sha256Header = sha, Refused = true };
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long written = 0;
        while (true)
        {
            int n;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(download.StallTimeout);
                try
                {
                    n = await body.ReadAsync(buffer, stall.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"no data for {download.StallTimeout.TotalSeconds:0} s after {written} bytes");
                }
            }
            if (n == 0) break;
            if (written + n > download.MaxBytes)
                return new ApiResult(status, [], null) { Sha256Header = sha, Written = written, TooLarge = true };
            await target.WriteAsync(buffer.AsMemory(0, n), ct);
            written += n;
            if (download.Written is { } progress) await progress(written);
        }
        await target.FlushAsync(ct);
        return new ApiResult(status, [], null) { Sha256Header = sha, Written = written };
    }

    /// <summary>After clock_skew: ask the server's clock (GET /agent/v1/time) and keep the difference; the error's own "now" is the fallback.</summary>
    private async Task FixClockAsync(long? nowFromError, CancellationToken ct)
    {
        long? serverNow = null;
        try
        {
            var r = await SendOnceAsync(HttpMethod.Get, "/agent/v1/time", null, signed: false, TimeSpan.FromSeconds(20), ct);
            if (r.IsSuccess) serverNow = JsonSerializer.Deserialize(r.Body, ProtocolJson.Default.TimeResponse)?.Now;
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or IOException or JsonException)
        {
            _logger.LogWarning("Could not read the server's clock: {Error}", e.Message);
        }
        serverNow ??= nowFromError;
        if (serverNow is null)
        {
            _logger.LogWarning("Server reported clock skew but gave no time; trying again unchanged");
            return;
        }
        var offset = _clock.SetServerTime(serverNow.Value);
        _logger.LogWarning("This PC's clock differs from the server's by {Seconds:0} s; using the server's time for signatures", offset.TotalSeconds);
    }

    private static ErrorBody? ParseError(byte[] body)
    {
        if (body.Length == 0) return null;
        try { return JsonSerializer.Deserialize(body, ProtocolJson.Default.ErrorResponse)?.Error; }
        catch (JsonException) { return null; }
    }

    private static byte[] Json<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.SerializeToUtf8Bytes(value, info);

    private static T Parse<T>(ApiResult r, JsonTypeInfo<T> info)
    {
        try
        {
            return JsonSerializer.Deserialize(r.Body, info) ?? throw new ApiException(r.Status, "bad_answer", "the server's answer was empty");
        }
        catch (JsonException e)
        {
            throw new ApiException(r.Status, "bad_answer", $"the server's answer is not the expected JSON: {e.Message}");
        }
    }

    private static ApiException Refused(ApiResult r, string what) =>
        new(r.Status, r.Error?.Code, $"{what}: server answered {r.Status} {r.Error?.Code} {r.Error?.Message}".TrimEnd());
}
