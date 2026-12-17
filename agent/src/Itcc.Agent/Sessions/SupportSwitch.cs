// ITCC Support (10 Dec 2026, the owner: "the user can switch it on and off, so when they need support, they switch on ITCC ...
// then once its on the user or the tech can do all the functions from itcc dashboard"). The helper's ITCC Support window sends
// support_request {action on|off|status, minutes, note}; the agent asks the server (POST /agent/v1/support) for the user Windows
// reported for that session (SID, user name, session: never the window's claims; only the display name and the note come from
// the helper, as plain text) and answers support_state. Every heartbeat answer carries the server's state too: when it changed
// (a technician ended it, it ran out, another session switched it) the agent pushes support_state (no id) to every attached helper,
// so the window and the tray icon follow within a heartbeat. The agent decides nothing here: the server keeps the state and
// refuses technicians' jobs while it is off (setting support_switch); the agent only relays.
using System.Text.Json;
using Itcc.Agent.Api;
using Itcc.Shared.Helper;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

/// <summary>Answers a helper's support_request: a support_state message with the state or an error (never throws).</summary>
public delegate Task<HelperMessage> SupportHandler(HelperPipeServer helper, HelperMessage request, CancellationToken ct);

public sealed class SupportSwitch(ApiClient api, HelperHub hub, ILogger logger)
{
    private readonly object _gate = new();
    private SupportStateResponse? _last;

    /// <summary>The last state the server gave (a heartbeat or an answer), null before the first.</summary>
    public SupportStateResponse? Last { get { lock (_gate) return _last; } }

    public async Task<HelperMessage> AnswerAsync(HelperPipeServer helper, HelperMessage request, CancellationToken ct)
    {
        var session = helper.Session;
        HelperMessage Fail(string text) => new() { Type = HelperTypes.SupportState, Id = request.Id, On = Last?.On ?? false, Required = Last?.Required ?? false, Error = text };
        if (session.Sid is null) return Fail("Windows did not say who is signed in to this session.");
        ApiResult r;
        try
        {
            r = await api.PostSupportAsync(new SupportRequest
            {
                Action = request.Action!, Sid = session.Sid, Username = Cut(session.Username, StaffTokens.MaxServerName),
                DisplayName = helper.Identity?.DisplayName is { } shown ? Cut(shown, StaffTokens.MaxServerName) : null, SessionId = session.SessionId,
                Minutes = request.Action == SupportActions.On ? request.Minutes : null,
                Note = request.Action == SupportActions.On && request.Note is { Length: > 0 } note ? Cut(note, SupportActions.MaxNote) : null,
            }, ct);
        }
        catch (ServerUnavailableException e)
        {
            logger.LogWarning("ITCC Support {Action} not sent: {Error}", request.Action, e.Message);
            return Fail("The ITCC server cannot be reached right now. Please check the internet connection and try again, or contact Mikroserv.");
        }
        catch (InvalidOperationException)
        {
            return Fail("This PC is not enrolled in ITCC yet.");
        }
        if (!r.IsSuccess)
        {
            logger.LogWarning("ITCC Support {Action} refused for session {Session}: {Status} {Code}", request.Action, session.SessionId, r.Status, r.Error?.Code);
            return Fail(r.Status switch
            {
                403 => "This PC is not approved in ITCC yet.",
                404 => "ITCC Support is not available on the ITCC server yet.",
                429 => "Support was switched too often. Please wait a minute and try again.",
                _ => "The ITCC server could not do that right now. Please try again later.",
            });
        }
        SupportStateResponse? state;
        try { state = JsonSerializer.Deserialize(r.Body, ProtocolJson.Default.SupportStateResponse); }
        catch (JsonException) { state = null; }
        if (state is null) return Fail("The ITCC server sent an answer that could not be read.");
        if (request.Action != SupportActions.Status)
            logger.LogInformation("ITCC Support {Action} by {User} (session {Session}): now {State}", request.Action, session.Username, session.SessionId, state.On ? $"on until {state.Until}" : "off");
        var changed = Remember(state);
        var answer = ToMessage(state, request.Id);
        // Other sessions' windows learn it too (the one that asked gets the answer itself).
        if (changed) _ = PushAsync(state, except: helper, ct);
        return answer;
    }

    /// <summary>From every heartbeat answer: pushes the state to the helpers when it changed.</summary>
    public void FromHeartbeat(SupportStateResponse? state)
    {
        if (state is null || !Remember(state)) return;
        logger.LogInformation("ITCC Support is now {State} (server)", state.On ? $"on until {state.Until}" : "off");
        _ = PushAsync(state, except: null, CancellationToken.None);
    }

    /// <summary>True when the state differs from the last one (the first one counts as a change).</summary>
    private bool Remember(SupportStateResponse state)
    {
        lock (_gate)
        {
            var same = _last is not null && _last.On == state.On && _last.Until == state.Until && _last.By == state.By && _last.Note == state.Note && _last.Required == state.Required;
            _last = state;
            return !same;
        }
    }

    private async Task PushAsync(SupportStateResponse state, HelperPipeServer? except, CancellationToken ct)
    {
        foreach (var h in hub.Helpers())
        {
            if (ReferenceEquals(h, except) || h is not HelperPipeServer { IsAttached: true } server) continue;
            await server.PushAsync(ToMessage(state, id: null), ct);
        }
    }

    /// <summary>The server's state as a support_state message, every text cut to the pipe's limits.</summary>
    public static HelperMessage ToMessage(SupportStateResponse s, string? id) => new()
    {
        Type = HelperTypes.SupportState, Id = id, On = s.On, Required = s.Required,
        Since = s.Since is { Length: <= 40 } since ? since : null, Until = s.Until is { Length: <= 40 } until ? until : null,
        By = s.By is { } by ? Plain(by, HelperMessages.MaxName) : null, Note = s.Note is { } note ? Plain(note, SupportActions.MaxNote) : null,
    };

    private static string Plain(string s, int max)
    {
        var clean = new string(s.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length > max ? clean[..max] : clean;
    }

    private static string Cut(string s, int max) => s.Length > max ? s[..max] : s;
}
