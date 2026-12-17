// The agent's end of one session's helper pipe (planning/03 5.2, 06 9.2): waits for the helper to connect, checks on
// Windows that the client is the process the agent started, sends hello {nonce, server_url, device_id, agent_version}
// and accepts only an attached {sid, username, display_name, session_id, hmac} whose HMAC proves it read this hello and
// whose SID and session are this session's (as Windows reported them, not as the helper claims). After that the agent asks
// (consent, notify, run_user_step), pings every 30 s (three unanswered, or one that cannot be written within 90 s = detached) and answers the helper's two requests,
// staff_token_request and support_request (ITCC Support, 10 Dec 2026), through the server. Everything the helper sends is data: a malformed frame, an unknown message, an
// answer to nothing that was asked or a consent answer with a bad HMAC closes the pipe. The agent never runs anything the
// helper asks for.
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Itcc.Shared;
using Itcc.Shared.Helper;
using Itcc.Shared.Tools;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

/// <summary>What the agent tells every helper in hello.</summary>
public sealed record HelperHelloContext(string ServerUrl, long DeviceId, string AgentVersion);

public sealed class HelperPipeOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan AttachTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(30);
    public int MissedPingsToDetach { get; init; } = 3;
    /// <summary>On top of the dialog's own timeout before the agent counts it as timed out.</summary>
    public TimeSpan ConsentGrace { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>On top of the step's timeout (the helper kills the script at its timeout and then answers).</summary>
    public TimeSpan StepGrace { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StaffTokenMinGap { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>A consent answer as evidence for the job result: who, what, when (the agent's clock), and why when nobody answered.</summary>
public sealed record ConsentOutcome(string Answer, string? Sid, DateTimeOffset At, string? Detail)
{
    public JsonObject Evidence()
    {
        var o = new JsonObject();
        if (Sid is not null) o["sid"] = Sid;
        o["answer"] = Answer;
        o["at"] = At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return o;
    }
}

public sealed record UserStepRequest(string Id, string ToolName, string ToolVersion, string Script, string ScriptSha256, string ParamsJson, int TimeoutS);

/// <summary>The helper's run of a step as a ProcessOutcome, or Error (code: detail) when it did not run or the helper failed.</summary>
public sealed record UserStepOutcome(ProcessOutcome? Outcome, string? Error);

/// <summary>A helper the tool runner can talk to.</summary>
public interface IHelperChannel
{
    UserSession Session { get; }
    HelperIdentity? Identity { get; }
    bool IsAttached { get; }
    Task<ConsentOutcome> AskConsentAsync(string title, string text, int timeoutS, CancellationToken ct);
    Task NotifyAsync(string title, string text, CancellationToken ct);
    Task<UserStepOutcome> RunUserStepAsync(UserStepRequest step, CancellationToken ct);
}

/// <summary>Answers a helper's staff_token_request: a staff_token message with url or error (never throws).</summary>
public delegate Task<HelperMessage> StaffTokenHandler(HelperPipeServer helper, string page, string requestId, CancellationToken ct);

public sealed class HelperPipeServer(UserSession session, string pipeName, HelperHelloContext hello, StaffTokenHandler staffToken,
    IClock clock, ILogger logger, HelperPipeOptions? options = null) : IHelperChannel, IAsyncDisposable
{
    private readonly HelperPipeOptions _options = options ?? new HelperPipeOptions();
    private readonly TaskCompletionSource<int?> _expectedClient = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _close = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Dictionary<string, (string Type, TaskCompletionSource<HelperMessage> Waiter)> _pending = new(StringComparer.Ordinal);
    private readonly string _nonce = HelperProof.NewNonce();
    private readonly Queue<string> _expired = new();       // ids the agent stopped waiting for: a late answer is dropped, not a fault
    private NamedPipeServerStream? _pipe;
    private long _nextId;
    private int _missedPings;
    private DateTimeOffset _lastStaffToken = DateTimeOffset.MinValue;
    private volatile bool _isAttached;
    private int _disposed;

    public UserSession Session => session;
    public string PipeName => pipeName;
    public HelperIdentity? Identity { get; private set; }
    public bool IsAttached => _isAttached;
    public string? DetachReason { get; private set; }
    public Task<bool> AttachedTask => _attached.Task;
    public Action<HelperPipeServer>? OnAttached { get; set; }
    public Action<HelperPipeServer>? OnDetached { get; set; }
    /// <summary>Answers the ITCC Support window's support_request (10 Dec 2026); null = "not available" (an agent without the server part).</summary>
    public SupportHandler? Support { get; set; }
    private DateTimeOffset _lastSupport = DateTimeOffset.MinValue;
    /// <summary>Answers cloud_request (10 Dec 2026); null = not available.</summary>
    public SupportHandler? Cloud { get; set; }
    private DateTimeOffset _lastCloudJoin = DateTimeOffset.MinValue;

    /// <summary>\\.\pipe\itcc-&lt;session&gt;-&lt;32 random hex characters&gt;.</summary>
    public static string NewPipeName(int sessionId) =>
        string.Create(CultureInfo.InvariantCulture, $"itcc-{sessionId}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))}");

    /// <summary>The helper's process id once it is started (null = do not check, e.g. tests and non-Windows).</summary>
    public void ExpectClient(int? processId) => _expectedClient.TrySetResult(processId);

    /// <summary>Listens, attaches and serves until the helper is gone. Never throws for the helper's mistakes; DetachReason says why it ended.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _close.Token);
        try
        {
            _pipe = HelperPipes.CreateServer(pipeName, session.Sid);
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connect.CancelAfter(_options.ConnectTimeout);
                try { await _pipe.WaitForConnectionAsync(connect.Token); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new HelperProtocolException($"no helper connected within {_options.ConnectTimeout.TotalSeconds:0} s"); }
            }
            var expected = await _expectedClient.Task.WaitAsync(TimeSpan.FromSeconds(10), stop.Token);
            var actual = HelperPipes.ClientProcessId(_pipe);
            if (expected is not null && actual is not null && expected != actual)
                throw new HelperProtocolException($"process {actual} connected, not the helper the agent started ({expected})");

            await SendAsync(new HelperMessage { Type = HelperTypes.Hello, Nonce = _nonce, ServerUrl = hello.ServerUrl, DeviceId = hello.DeviceId, AgentVersion = hello.AgentVersion }, stop.Token);
            var attached = await ReadAsync(_options.AttachTimeout, stop.Token) ?? throw new HelperProtocolException("the helper closed the pipe before attaching");
            CheckAttached(attached);
            Identity = new HelperIdentity(attached.Sid!, attached.Username!, attached.DisplayName, attached.SessionId!.Value, attached.HelperVersion!);
            logger.LogInformation("Helper attached in session {Session} for {User} (helper {Version})", session.SessionId, session.Username, Identity.HelperVersion);
            OnAttached?.Invoke(this);                        // queued before anyone can see the helper attached, so it is never flushed late
            _isAttached = true;
            _attached.TrySetResult(true);

            var pings = PingLoopAsync(stop);
            try
            {
                while (true)
                {
                    var m = await ReadAsync(Timeout.InfiniteTimeSpan, stop.Token);
                    if (m is null) { DetachReason = "the helper closed the pipe (its process ended: the user signed out, Windows is restarting, or the helper stopped)"; break; }
                    Handle(m, stop.Token);
                }
            }
            finally
            {
                await stop.CancelAsync();
                try { await pings; } catch (OperationCanceledException) { }
            }
        }
        catch (HelperProtocolException e)
        {
            DetachReason ??= e.Message;
            logger.LogWarning("Helper pipe of session {Session} closed: {Reason}", session.SessionId, e.Message);
        }
        catch (OperationCanceledException)
        {
            DetachReason ??= ct.IsCancellationRequested ? "the agent is stopping" : "closed by the agent";
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            DetachReason ??= $"pipe error: {e.Message}";
            logger.LogWarning("Helper pipe of session {Session} failed: {Error}", session.SessionId, e.Message);
        }
        finally
        {
            var wasAttached = _isAttached;
            _isAttached = false;
            _attached.TrySetResult(false);
            lock (_pending)
            {
                foreach (var (_, waiter) in _pending.Values) waiter.TrySetException(new HelperLostException(DetachReason ?? "the helper left"));
                _pending.Clear();
            }
            if (_pipe is not null) await _pipe.DisposeAsync();
            if (wasAttached) OnDetached?.Invoke(this);
        }
    }

    private void CheckAttached(HelperMessage m)
    {
        if (m.Type != HelperTypes.Attached) throw new HelperProtocolException($"the first message must be attached, not {m.Type}");
        if (!HelperProof.Matches(HelperProof.Attached(_nonce, m.Sid!, m.SessionId!.Value), m.Hmac))
            throw new HelperProtocolException("the attach proof (HMAC over this pipe's nonce) is wrong");
        if (m.SessionId != session.SessionId) throw new HelperProtocolException($"the helper says session {m.SessionId}; this pipe is for session {session.SessionId}");
        if (session.Sid is null || !string.Equals(m.Sid, session.Sid, StringComparison.OrdinalIgnoreCase))
            throw new HelperProtocolException($"the helper says it runs as {m.Sid}; Windows says session {session.SessionId} belongs to {session.Sid ?? "an unknown SID"}");
    }

    private void Handle(HelperMessage m, CancellationToken ct)
    {
        switch (m.Type)
        {
            case HelperTypes.Pong:
                Interlocked.Exchange(ref _missedPings, 0);
                break;
            case HelperTypes.Ping:
                _ = SendQuietlyAsync(new HelperMessage { Type = HelperTypes.Pong, Id = m.Id }, ct);
                break;
            case HelperTypes.ConsentResult:
            case HelperTypes.StepResult:
                TaskCompletionSource<HelperMessage>? waiter = null;
                lock (_pending)
                {
                    if (_pending.TryGetValue(m.Id!, out var p) && p.Type == m.Type) { _pending.Remove(m.Id!); waiter = p.Waiter; }
                }
                if (waiter is null)
                {
                    bool late;
                    lock (_pending) late = _expired.Contains(m.Id!);
                    if (late)
                    {
                        logger.LogInformation("Helper of session {Session}: {Type} {Id} came after the agent stopped waiting; ignored", session.SessionId, m.Type, m.Id);
                        break;
                    }
                    throw new HelperProtocolException($"{m.Type} {m.Id} answers nothing the agent asked");
                }
                if (m.Type == HelperTypes.ConsentResult && !HelperProof.Matches(HelperProof.ConsentAnswer(_nonce, m.Id!, m.Answer!, m.At!), m.Hmac))
                {
                    waiter.TrySetException(new HelperLostException("the consent answer failed its proof (HMAC)"));
                    throw new HelperProtocolException("a consent answer failed its proof (HMAC)");
                }
                waiter.TrySetResult(m);
                break;
            case HelperTypes.StaffTokenRequest:
                var now = clock.UtcNow;
                if (now - _lastStaffToken < _options.StaffTokenMinGap)
                {
                    _ = SendQuietlyAsync(new HelperMessage { Type = HelperTypes.StaffToken, Id = m.Id, Error = "Please wait a moment before asking again." }, ct);
                    break;
                }
                _lastStaffToken = now;
                _ = AnswerStaffTokenAsync(m, ct);
                break;
            case HelperTypes.SupportRequest:
                var at = clock.UtcNow;
                if (m.Action != SupportActions.Status && at - _lastSupport < _options.StaffTokenMinGap)
                {
                    _ = SendQuietlyAsync(new HelperMessage { Type = HelperTypes.SupportState, Id = m.Id, On = false, Required = false, Error = "Please wait a moment before switching again." }, ct);
                    break;
                }
                if (m.Action != SupportActions.Status) _lastSupport = at;
                _ = AnswerSupportAsync(m, ct);
                break;
            case HelperTypes.CloudRequest:
                var asked = clock.UtcNow;
                if (m.Action == CloudActions.Join && asked - _lastCloudJoin < _options.StaffTokenMinGap)
                {
                    _ = SendQuietlyAsync(new HelperMessage { Type = HelperTypes.CloudState, Id = m.Id, Error = "Please wait a moment before asking again." }, ct);
                    break;
                }
                if (m.Action == CloudActions.Join) _lastCloudJoin = asked;
                _ = AnswerCloudAsync(m, ct);
                break;
            case HelperTypes.Attached:
                throw new HelperProtocolException("attached came twice");
            default:
                throw new HelperProtocolException($"unexpected {m.Type}");
        }
    }

    private async Task AnswerStaffTokenAsync(HelperMessage m, CancellationToken ct)
    {
        HelperMessage answer;
        try { answer = await staffToken(this, m.Page!, m.Id!, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Staff link for session {Session} failed: {Error}", session.SessionId, e.Message);
            answer = new HelperMessage { Type = HelperTypes.StaffToken, Id = m.Id, Error = "The ITCC server could not make a link right now. Please try again later." };
        }
        await SendQuietlyAsync(answer, ct);
    }

    private async Task AnswerSupportAsync(HelperMessage m, CancellationToken ct)
    {
        HelperMessage answer;
        var handler = Support;
        if (handler is null) answer = new HelperMessage { Type = HelperTypes.SupportState, Id = m.Id, On = false, Required = false, Error = "ITCC Support is not available on this PC yet." };
        else
        {
            try { answer = await handler(this, m, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("ITCC Support for session {Session} failed: {Error}", session.SessionId, e.Message);
                answer = new HelperMessage { Type = HelperTypes.SupportState, Id = m.Id, On = false, Required = false, Error = "The ITCC server could not do that right now. Please try again later." };
            }
        }
        await SendQuietlyAsync(answer, ct);
    }

    private async Task AnswerCloudAsync(HelperMessage m, CancellationToken ct)
    {
        HelperMessage answer;
        var handler = Cloud;
        if (handler is null) answer = new HelperMessage { Type = HelperTypes.CloudState, Id = m.Id, Error = "This is not available on this PC yet." };
        else
        {
            try { answer = await handler(this, m, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("cloud_request for session {Session} failed: {Error}", session.SessionId, e.Message);
                answer = new HelperMessage { Type = HelperTypes.CloudState, Id = m.Id, Error = "The ITCC server could not do that right now. Please try again later." };
            }
        }
        await SendQuietlyAsync(answer, ct);
    }

    /// <summary>Sends a support_state the agent learned (no id) to this helper; a helper that is gone is skipped quietly.</summary>
    public Task PushAsync(HelperMessage state, CancellationToken ct) => IsAttached ? SendQuietlyAsync(state, ct) : Task.CompletedTask;

    private async Task PingLoopAsync(CancellationTokenSource stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(_options.PingEvery, stop.Token);
            if (Interlocked.Increment(ref _missedPings) > _options.MissedPingsToDetach)
            {
                DetachReason ??= $"{_options.MissedPingsToDetach} pings in a row were not answered";
                logger.LogWarning("Helper of session {Session}: {Reason}; detaching", session.SessionId, DetachReason);
                await stop.CancelAsync();
                return;
            }
            // A ping must be written within the detach window. A helper that does not read its pipe makes a write wait for
            // ever once the pipe's buffer is full (on Windows at once with small buffers): that is a lost helper too, never a
            // ping loop stuck on one write (CI run 38045439391).
            var window = _options.PingEvery * Math.Max(1, _options.MissedPingsToDetach);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            bounded.CancelAfter(window);
            try
            {
                await SendAsync(new HelperMessage { Type = HelperTypes.Ping, Id = NextId("p") }, bounded.Token);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                DetachReason ??= $"{_options.MissedPingsToDetach} pings in a row were not answered (a ping could not even be written within {window.TotalSeconds:0.#} s: the helper does not read its pipe)";
                logger.LogWarning("Helper of session {Session}: {Reason}; detaching", session.SessionId, DetachReason);
                await stop.CancelAsync();
                return;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or HelperLostException or InvalidOperationException)
            {
                logger.LogDebug("Helper of session {Session}: ping not sent ({Error})", session.SessionId, e.Message);
            }
        }
    }

    // ---- what the tool runner asks -------------------------------------------------------------------------------------

    public async Task<ConsentOutcome> AskConsentAsync(string title, string text, int timeoutS, CancellationToken ct)
    {
        var sid = Identity?.Sid ?? session.Sid;
        if (!_isAttached) return new ConsentOutcome(ConsentAnswers.NoUser, sid, clock.UtcNow, "the helper is not attached");
        var id = NextId("c");
        try
        {
            var answer = await AskAsync(new HelperMessage { Type = HelperTypes.Consent, Id = id, Title = title, Text = text, TimeoutS = timeoutS },
                HelperTypes.ConsentResult, TimeSpan.FromSeconds(timeoutS) + _options.ConsentGrace, ct);
            return new ConsentOutcome(answer.Answer!, sid, clock.UtcNow, null);
        }
        catch (TimeoutException)
        {
            return new ConsentOutcome(ConsentAnswers.Timeout, sid, clock.UtcNow, "the helper did not answer in time");
        }
        catch (HelperLostException e)
        {
            return new ConsentOutcome(ConsentAnswers.NoUser, sid, clock.UtcNow, $"the helper left before answering: {e.Message}");
        }
    }

    public async Task NotifyAsync(string title, string text, CancellationToken ct)
    {
        if (!_isAttached) return;
        await SendQuietlyAsync(new HelperMessage { Type = HelperTypes.Notify, Title = title, Text = text }, ct);
    }

    public async Task<UserStepOutcome> RunUserStepAsync(UserStepRequest step, CancellationToken ct)
    {
        if (!_isAttached) return new UserStepOutcome(null, "helper_lost: the helper is not attached");
        HelperMessage r;
        try
        {
            r = await AskAsync(new HelperMessage
            {
                Type = HelperTypes.RunUserStep, Id = step.Id, ToolName = step.ToolName, ToolVersion = step.ToolVersion, Script = step.Script,
                ScriptSha256 = step.ScriptSha256, ParamsJson = step.ParamsJson, TimeoutS = step.TimeoutS,
            }, HelperTypes.StepResult, TimeSpan.FromSeconds(step.TimeoutS) + _options.StepGrace, ct);
        }
        catch (TimeoutException)
        {
            return new UserStepOutcome(null, $"timeout: the helper did not answer within {step.TimeoutS} s plus {_options.StepGrace.TotalSeconds:0} s");
        }
        catch (HelperLostException e)
        {
            return new UserStepOutcome(null, $"helper_lost: {e.Message}");
        }
        catch (HelperProtocolException e)
        {
            return new UserStepOutcome(null, $"step_too_large: {e.Message}");
        }
        if (r.Error is { } error) return new UserStepOutcome(null, error.Contains(':', StringComparison.Ordinal) ? error : $"helper_error: {error}");
        // Cap again on this side: the helper's text is data, and the frame limit already bounds it.
        var stdout = new CappedText();
        stdout.Append(r.Stdout ?? "");
        var stderr = new CappedText();
        stderr.Append(r.Stderr ?? "");
        return new UserStepOutcome(new ProcessOutcome
        {
            ExitCode = r.TimedOut == true ? null : r.ExitCode,
            TimedOut = r.TimedOut == true,
            Stdout = stdout.ToString(),
            Stderr = stderr.ToString(),
            StdoutTruncated = (r.StdoutTruncated ?? false) || stdout.Truncated,
            StderrTruncated = (r.StderrTruncated ?? false) || stderr.Truncated,
            Duration = TimeSpan.FromMilliseconds(r.DurationMs ?? 0),
        }, null);
    }

    private async Task<HelperMessage> AskAsync(HelperMessage request, string answerType, TimeSpan within, CancellationToken ct)
    {
        var waiter = new TaskCompletionSource<HelperMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (!_isAttached) throw new HelperLostException(DetachReason ?? "the helper left");
            _pending[request.Id!] = (answerType, waiter);
        }
        try
        {
            await SendAsync(request, ct);
            return await waiter.Task.WaitAsync(within, ct);
        }
        catch (IOException e)
        {
            throw new HelperLostException(e.Message);
        }
        catch (ObjectDisposedException e)
        {
            throw new HelperLostException(e.Message);
        }
        finally
        {
            lock (_pending)
            {
                _pending.Remove(request.Id!);
                if (!waiter.Task.IsCompleted)
                {
                    _expired.Enqueue(request.Id!);
                    while (_expired.Count > 32) _expired.Dequeue();
                }
            }
        }
    }

    private async Task<HelperMessage?> ReadAsync(TimeSpan within, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (within != Timeout.InfiniteTimeSpan) limit.CancelAfter(within);
        JsonObject? frame;
        try { frame = await HelperFrames.ReadAsync(_pipe!, limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HelperProtocolException($"the helper sent nothing within {within.TotalSeconds:0} s"); }
        return frame is null ? null : HelperMessages.Parse(frame, fromHelper: true);
    }

    private async Task SendAsync(HelperMessage m, CancellationToken ct)
    {
        var json = HelperMessages.ToJson(m);
        var pipe = _pipe ?? throw new HelperLostException("the pipe is not open");
        await _send.WaitAsync(ct);
        try { await HelperFrames.WriteAsync(pipe, json, ct); }
        finally { _send.Release(); }
    }

    private async Task SendQuietlyAsync(HelperMessage m, CancellationToken ct)
    {
        try { await SendAsync(m, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or HelperLostException or InvalidOperationException)
        {
            logger.LogDebug("Helper of session {Session}: {Type} not sent ({Error})", session.SessionId, m.Type, e.Message);
        }
    }

    private string NextId(string prefix) => prefix + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);

    /// <summary>Closes the pipe (RunAsync then ends).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _expectedClient.TrySetResult(null);
        await _close.CancelAsync();
    }
}

/// <summary>The helper left (or its answer could not be trusted) before it answered.</summary>
public sealed class HelperLostException(string message) : Exception(message);
