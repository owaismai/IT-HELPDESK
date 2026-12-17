// The helper's side of the pipe (itcc-helper.exe; the Linux tests drive the same class as their fake helper): waits for
// the agent's hello, answers attached with the HMAC proof, then serves the agent's requests until the pipe closes:
// consent (asks the user through IHelperUserInterface, signs the answer), notify (a toast), run_user_step (UserStepExecutor),
// ping (pong). It sends only staff_token_request (tray menu) and support_request (the ITCC Support window, 10 Dec 2026) of its own and accepts a staff link only on the ITCC server
// address the agent named in hello. It executes nothing that did not come over this pipe from the agent. When the agent
// is silent for too long or the pipe breaks, RunAsync ends and the helper exits (the agent starts a new one).
// When Windows ends the user's session (sign-out, restart, shutdown) the helper calls SessionEndingAsync first: every
// running user step is answered with session_ended, so the job says why it stopped instead of "the helper closed the pipe"
// (7 Dec 2026: a run-as-user job on an office PC failed that way when the PC was restarted and looked like an ITCC fault).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Itcc.Shared.Helper;

/// <summary>What the helper shows the user. Implemented with WinForms in itcc-helper.exe and with scripted answers in tests.</summary>
public interface IHelperUserInterface
{
    /// <summary>Shows the consent dialog; returns allow, deny or timeout, at the latest when <paramref name="timeout"/> has passed.</summary>
    Task<string> AskConsentAsync(string title, string text, TimeSpan timeout, CancellationToken ct);

    /// <summary>A toast (balloon) notification.</summary>
    void Notify(string title, string text);
}

/// <summary>Who the helper runs as: the signed-in user's SID, DOMAIN\user, display name, session and the helper's version.</summary>
public sealed record HelperIdentity(string Sid, string Username, string? DisplayName, int SessionId, string HelperVersion);

/// <summary>The agent refused or could not answer a helper request (e.g. a staff link); Message is safe to show the user.</summary>
public sealed class HelperRequestException(string message) : Exception(message);

public sealed class HelperConnectionOptions
{
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The agent pings every 30 s; nothing from it for this long means it is gone.</summary>
    public TimeSpan AgentSilence { get; init; } = TimeSpan.FromSeconds(100);
    public TimeSpan StaffTokenTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>A consent dialog must have answered by its timeout plus this (else "timeout" is sent).</summary>
    public TimeSpan ConsentGrace { get; init; } = TimeSpan.FromSeconds(5);
}

public sealed class HelperConnection(Stream pipe, HelperIdentity me, IHelperUserInterface ui, UserStepExecutor steps,
    HelperConnectionOptions? options = null, Action<string>? log = null) : IAsyncDisposable
{
    private readonly HelperConnectionOptions _options = options ?? new HelperConnectionOptions();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly SemaphoreSlim _oneDialog = new(1, 1);
    private readonly SemaphoreSlim _oneStep = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<HelperMessage>> _pending = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<HelperMessage> _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _closing = new();
    private readonly List<Task> _work = [];
    private readonly HashSet<string> _runningSteps = new(StringComparer.Ordinal);
    private string? _sessionEnding;
    private long _nextId;
    private int _disposed;

    /// <summary>Completes with the agent's hello once attached.</summary>
    public Task<HelperMessage> Attached => _attached.Task;

    public HelperMessage? Hello => _attached.Task.IsCompletedSuccessfully ? _attached.Task.Result : null;

    /// <summary>Attaches and serves until the pipe closes, the agent falls silent or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        try
        {
            var hello = await ReadAsync(_options.HelloTimeout, stop.Token) ?? throw new HelperProtocolException("the pipe closed before hello");
            if (hello.Type != HelperTypes.Hello) throw new HelperProtocolException($"the first message must be hello, not {hello.Type}");
            await SendAsync(new HelperMessage
            {
                Type = HelperTypes.Attached, Sid = me.Sid, Username = me.Username, DisplayName = me.DisplayName, SessionId = me.SessionId,
                HelperVersion = me.HelperVersion, Hmac = HelperProof.Attached(hello.Nonce!, me.Sid, me.SessionId),
            }, stop.Token);
            _attached.TrySetResult(hello);
            log?.Invoke($"attached to the agent {hello.AgentVersion} (device {hello.DeviceId}, server {hello.ServerUrl})");

            while (true)
            {
                var m = await ReadAsync(_options.AgentSilence, stop.Token);
                if (m is null) { log?.Invoke("the agent closed the pipe"); return; }
                Dispatch(m, hello, stop.Token);
            }
        }
        catch (Exception e) when (!_attached.Task.IsCompleted)
        {
            _attached.TrySetException(e);
            throw;
        }
        finally
        {
            await _closing.CancelAsync();
            lock (_pending)
            {
                foreach (var waiting in _pending.Values) waiting.TrySetException(new HelperRequestException("The connection to the ITCC agent was lost."));
                _pending.Clear();
            }
            Task[] work;
            lock (_work) work = [.. _work];
            try { await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (Exception) { /* work ends with the pipe; nothing more to report */ }
        }
    }

    private void Dispatch(HelperMessage m, HelperMessage hello, CancellationToken ct)
    {
        switch (m.Type)
        {
            case HelperTypes.Ping:
                Track(SendAsync(new HelperMessage { Type = HelperTypes.Pong, Id = m.Id }, ct));
                break;
            case HelperTypes.Pong:
                break;
            case HelperTypes.Notify:
                try { ui.Notify(m.Title!, m.Text!); }
                catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { log?.Invoke($"notification not shown: {e.Message}"); }
                break;
            case HelperTypes.Consent:
                Track(AnswerConsentAsync(m, hello.Nonce!, ct));
                break;
            case HelperTypes.RunUserStep:
                Track(RunStepAsync(m, ct));
                break;
            case HelperTypes.StaffToken:
                TaskCompletionSource<HelperMessage>? waiter;
                lock (_pending)
                {
                    if (_pending.Remove(m.Id!, out waiter)) { }
                }
                if (waiter is null) throw new HelperProtocolException($"staff_token {m.Id} answers nothing that was asked");
                waiter.TrySetResult(m);
                break;
            case HelperTypes.SupportState:
                // An answer to the window's request (its id; one that came after the window stopped waiting is only shown), or a
                // change the agent pushed (no id): a technician ended it, it ran out, or another session switched it.
                if (m.Id is not null)
                {
                    TaskCompletionSource<HelperMessage>? supportWaiter;
                    lock (_pending) _pending.Remove(m.Id, out supportWaiter);
                    supportWaiter?.TrySetResult(m);
                }
                if (m.Error is null) RaiseSupportChanged(m);
                break;
            case HelperTypes.CloudState:
                TaskCompletionSource<HelperMessage>? cloudWaiter;
                lock (_pending) _pending.Remove(m.Id!, out cloudWaiter);
                cloudWaiter?.TrySetResult(m);
                break;
            case HelperTypes.Hello:
                throw new HelperProtocolException("hello came twice");
            default:
                throw new HelperProtocolException($"unexpected {m.Type}");
        }
    }

    private async Task AnswerConsentAsync(HelperMessage m, string nonce, CancellationToken ct)
    {
        await _oneDialog.WaitAsync(ct);
        try
        {
            var timeout = TimeSpan.FromSeconds(m.TimeoutS!.Value);
            string answer;
            try
            {
                answer = await ui.AskConsentAsync(m.Title!, m.Text!, timeout, ct).WaitAsync(timeout + _options.ConsentGrace, ct);
            }
            catch (TimeoutException)
            {
                answer = ConsentAnswers.Timeout;
            }
            if (answer is not (ConsentAnswers.Allow or ConsentAnswers.Deny or ConsentAnswers.Timeout)) answer = ConsentAnswers.Deny;
            var at = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            log?.Invoke($"consent {m.Id}: {answer}");
            await SendAsync(new HelperMessage { Type = HelperTypes.ConsentResult, Id = m.Id, Answer = answer, At = at, Hmac = HelperProof.ConsentAnswer(nonce, m.Id!, answer, at) }, ct);
        }
        finally
        {
            _oneDialog.Release();
        }
    }

    private async Task RunStepAsync(HelperMessage m, CancellationToken ct)
    {
        string? ending;
        lock (_runningSteps)
        {
            ending = _sessionEnding;
            if (ending is null) _runningSteps.Add(m.Id!);
        }
        if (ending is not null)
        {
            log?.Invoke($"user step {m.Id}: not started, {ending}");
            await SendAsync(SessionEnded(m.Id!, ending, started: false), ct);
            return;
        }
        try
        {
            await _oneStep.WaitAsync(ct);
            try
            {
                log?.Invoke($"user step {m.Id}: {m.ToolName} {m.ToolVersion}");
                var result = await steps.RunAsync(m, ct);
                log?.Invoke($"user step {m.Id}: exit {result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"}{(result.TimedOut == true ? " (timed out)" : "")}{(result.Error is null ? "" : $" {result.Error}")}");
                bool mine;
                lock (_runningSteps) mine = _runningSteps.Remove(m.Id!);
                if (mine) await SendAsync(result, ct);
                else log?.Invoke($"user step {m.Id}: already answered with session_ended; this result is not sent");
            }
            finally
            {
                _oneStep.Release();
            }
        }
        finally
        {
            lock (_runningSteps) _runningSteps.Remove(m.Id!);
        }
    }

    private static HelperMessage SessionEnded(string id, string why, bool started) => new()
    {
        Type = HelperTypes.StepResult, Id = id, TimedOut = false, Stdout = "", Stderr = "",
        Error = $"session_ended: {why}; the step {(started ? "was stopped before it finished" : "did not start")}",
    };

    /// <summary>
    /// Windows is ending this user's session (sign-out, restart or shutdown; <paramref name="why"/> says which): answers
    /// every running user step with session_ended within <paramref name="within"/> and refuses new ones the same way.
    /// Returns how many running steps were answered. Safe to call more than once.
    /// </summary>
    public async Task<int> SessionEndingAsync(string why, TimeSpan within)
    {
        string[] ids;
        lock (_runningSteps)
        {
            _sessionEnding ??= why;
            ids = [.. _runningSteps];
            _runningSteps.Clear();
        }
        log?.Invoke($"Windows is ending the session: {why}; {ids.Length} running user step(s) answered with session_ended");
        if (ids.Length == 0 || !_attached.Task.IsCompletedSuccessfully) return ids.Length;
        using var limit = new CancellationTokenSource(within);
        foreach (var id in ids)
        {
            try { await SendAsync(SessionEnded(id, why, started: true), limit.Token); }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                log?.Invoke($"user step {id}: session_ended not sent ({e.Message})");
            }
        }
        return ids.Length;
    }

    /// <summary>Asks the agent for a one-time link to a self-service page (help, install, device) for this user.</summary>
    public async Task<Uri> RequestStaffTokenAsync(string page, CancellationToken ct)
    {
        if (!StaffPages.All.Contains(page)) throw new ArgumentException($"unknown page {page}", nameof(page));
        var hello = Hello ?? throw new HelperRequestException("The ITCC agent is not connected yet.");
        var id = "h" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<HelperMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (_closing.IsCancellationRequested) throw new HelperRequestException("The connection to the ITCC agent was lost.");
            _pending[id] = waiter;
        }
        try
        {
            await SendAsync(new HelperMessage { Type = HelperTypes.StaffTokenRequest, Id = id, Page = page }, ct);
            HelperMessage answer;
            try { answer = await waiter.Task.WaitAsync(_options.StaffTokenTimeout, ct); }
            catch (TimeoutException) { throw new HelperRequestException("The ITCC agent did not answer in time. Please try again in a minute."); }
            if (answer.Error is { } error) throw new HelperRequestException(error);
            var url = new Uri(answer.Url!);
            if (!SameServer(url, new Uri(hello.ServerUrl!)))
                throw new HelperRequestException("The link the agent sent is not on the ITCC server; it was not opened.");
            return url;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    /// <summary>ITCC Support's state changed or was read (support_state without an error). Raised on the pipe's reader, not the UI thread.</summary>
    public event Action<HelperMessage>? SupportChanged;

    /// <summary>The last support state the agent sent (null before the first).</summary>
    public HelperMessage? LastSupport { get; private set; }

    private void RaiseSupportChanged(HelperMessage m)
    {
        LastSupport = m;
        try { SupportChanged?.Invoke(m); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { log?.Invoke($"support state not shown: {e.Message}"); }
    }

    /// <summary>
    /// The ITCC Support window's switch (10 Dec 2026): on (minutes 15..720, an optional note), off, or status. Returns the state the
    /// server answered; throws HelperRequestException with words to show when the agent or server could not do it.
    /// </summary>
    public async Task<HelperMessage> RequestSupportAsync(string action, int? minutes, string? note, CancellationToken ct)
    {
        if (!SupportActions.All.Contains(action)) throw new ArgumentException($"unknown action {action}", nameof(action));
        if (Hello is null) throw new HelperRequestException("The ITCC agent is not connected yet.");
        var id = "s" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<HelperMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (_closing.IsCancellationRequested) throw new HelperRequestException("The connection to the ITCC agent was lost.");
            _pending[id] = waiter;
        }
        try
        {
            var on = action == SupportActions.On;
            note = on && !string.IsNullOrWhiteSpace(note) ? new string(note.Trim().Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').Take(SupportActions.MaxNote).ToArray()) : null;
            await SendAsync(new HelperMessage
            {
                Type = HelperTypes.SupportRequest, Id = id, Action = action,
                Minutes = on && minutes is { } m ? Math.Clamp(m, SupportActions.MinMinutes, SupportActions.MaxMinutes) : null, Note = note,
            }, ct);
            HelperMessage answer;
            try { answer = await waiter.Task.WaitAsync(_options.StaffTokenTimeout, ct); }
            catch (TimeoutException) { throw new HelperRequestException("The ITCC agent did not answer in time. Please try again in a minute."); }
            if (answer.Error is { } error) throw new HelperRequestException(error);
            return answer;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    /// <summary>True when the agent understands cloud_request (0.6.0 and later; an older one would drop the pipe).</summary>
    public bool AgentKnowsCloud => Hello?.AgentVersion is { } v && Version.TryParse(v.Split('-', '+')[0], out var have) && have >= CloudActions.FirstAgent;

    /// <summary>
    /// 10 Dec 2026: how this PC stands (status) or "Add this computer to Mikroserv cloud" (join, with who asks). Answers the agent's
    /// cloud_state; throws HelperRequestException with a message for the user when it could not.
    /// </summary>
    public async Task<HelperMessage> RequestCloudAsync(string action, string? person, string? contact, string? note, CancellationToken ct)
    {
        if (action is not (CloudActions.Status or CloudActions.Join)) throw new ArgumentException($"unknown action {action}", nameof(action));
        if (Hello is null) throw new HelperRequestException("The ITCC agent is not connected yet.");
        if (!AgentKnowsCloud) throw new HelperRequestException("This needs a newer ITCC agent on this PC.");
        var id = "c" + Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<HelperMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (_closing.IsCancellationRequested) throw new HelperRequestException("The connection to the ITCC agent was lost.");
            _pending[id] = waiter;
        }
        try
        {
            static string? Clean(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null
                : new string(v.Trim().Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').Take(max).ToArray());
            var join = action == CloudActions.Join;
            await SendAsync(new HelperMessage
            {
                Type = HelperTypes.CloudRequest, Id = id, Action = action,
                Person = join ? Clean(person, CloudActions.MaxField)?.Replace("\r", " ").Replace("\n", " ") : null,
                Contact = join ? Clean(contact, CloudActions.MaxField)?.Replace("\r", " ").Replace("\n", " ") : null,
                Note = join ? Clean(note, SupportActions.MaxNote) : null,
            }, ct);
            HelperMessage answer;
            try { answer = await waiter.Task.WaitAsync(_options.StaffTokenTimeout, ct); }
            catch (TimeoutException) { throw new HelperRequestException("The ITCC agent did not answer in time. Please try again in a minute."); }
            if (answer.Error is { } error) throw new HelperRequestException(error);
            return answer;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    /// <summary>Same scheme, host and port as the server the agent talks to (https unless that server is plain http).</summary>
    public static bool SameServer(Uri url, Uri server) =>
        url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp) &&
        string.Equals(url.GetLeftPart(UriPartial.Authority), server.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    private async Task<HelperMessage?> ReadAsync(TimeSpan within, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(within);
        JsonObject? frame;
        try
        {
            frame = await HelperFrames.ReadAsync(pipe, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HelperProtocolException($"nothing from the agent for {within.TotalSeconds:0} s");
        }
        catch (IOException e)
        {
            log?.Invoke($"the pipe broke: {e.Message}");
            return null;                                     // the agent is gone (closed or reset): same as a clean close
        }
        return frame is null ? null : HelperMessages.Parse(frame, fromHelper: false);
    }

    private async Task SendAsync(HelperMessage m, CancellationToken ct)
    {
        var json = HelperMessages.ToJson(m);
        await _send.WaitAsync(ct);
        try { await HelperFrames.WriteAsync(pipe, json, ct); }
        finally { _send.Release(); }
    }

    private void Track(Task task)
    {
        lock (_work)
        {
            _work.RemoveAll(t => t.IsCompleted);
            _work.Add(task.ContinueWith(t =>
            {
                if (t.Exception is { } e && !_closing.IsCancellationRequested) log?.Invoke($"request failed: {e.GetBaseException().Message}");
            }, TaskScheduler.Default));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _closing.CancelAsync();
        await pipe.DisposeAsync();
    }
}
