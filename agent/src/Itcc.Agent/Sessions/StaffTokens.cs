// Answers the tray menu's "Fix a problem" / "Install an app" / "My PC": asks the server for a one-time link bound to this
// device and the session's user (POST /agent/v1/staff-token {sid, username, display_name, session_id, page} -> {url,
// expires_at}). The SID, user name and session sent are the ones Windows reported for the session, not the helper's
// claims; only the display name comes from the helper (checked plain text). The link must be on the same server origin
// the agent talks to, or it is not passed on. The agent never sees a session cookie; it only relays the server's link.
using System.Text.Json;
using Itcc.Agent.Api;
using Itcc.Shared.Helper;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

public sealed class StaffTokens(ApiClient api, Func<Uri> serverUrl, ILogger logger)
{
    /// <summary>The server's limit on display_name and username (api/schemas/staff_token.json).</summary>
    public const int MaxServerName = 200;

    public async Task<HelperMessage> AnswerAsync(HelperPipeServer helper, string page, string requestId, CancellationToken ct)
    {
        var session = helper.Session;
        HelperMessage Fail(string text) => new() { Type = HelperTypes.StaffToken, Id = requestId, Error = text };
        if (session.Sid is null) return Fail("Windows did not say who is signed in to this session.");
        ApiResult r;
        try
        {
            r = await api.PostStaffTokenAsync(new StaffTokenRequest
            {
                Sid = session.Sid, Username = Cut(session.Username), DisplayName = helper.Identity?.DisplayName is { } shown ? Cut(shown) : null,
                SessionId = session.SessionId, Page = page,
            }, ct);
        }
        catch (ServerUnavailableException e)
        {
            logger.LogWarning("Staff link not made: {Error}", e.Message);
            return Fail("The ITCC server cannot be reached right now. Please try again later.");
        }
        catch (InvalidOperationException)
        {
            return Fail("This PC is not enrolled in ITCC yet.");
        }
        if (!r.IsSuccess)
        {
            logger.LogWarning("Staff link refused for session {Session}: {Status} {Code}", session.SessionId, r.Status, r.Error?.Code);
            return Fail(r.Status switch
            {
                403 => "This PC is not approved in ITCC yet.",
                429 => "Too many links were asked for from this PC. Please wait a minute and try again.",
                404 => "Self-service links are not available on the ITCC server yet.",
                _ => "The ITCC server could not make a link right now. Please try again later.",
            });
        }
        StaffTokenResponse? body;
        try { body = JsonSerializer.Deserialize(r.Body, ProtocolJson.Default.StaffTokenResponse); }
        catch (JsonException) { body = null; }
        if (body?.Url is not { } text || !Uri.TryCreate(text, UriKind.Absolute, out var url) || !HelperConnection.SameServer(url, serverUrl()))
        {
            logger.LogWarning("Staff link for session {Session} is not on the ITCC server's address; not passed on", session.SessionId);
            return Fail("The ITCC server sent a link that cannot be opened.");
        }
        logger.LogInformation("Staff link ({Page}) made for session {Session} ({User})", page, session.SessionId, session.Username);
        return new HelperMessage { Type = HelperTypes.StaffToken, Id = requestId, Url = url.AbsoluteUri, ExpiresAt = body.ExpiresAt is { Length: <= 40 } expires ? expires : null };
    }

    private static string Cut(string s) => s.Length > MaxServerName ? s[..MaxServerName] : s;
}
