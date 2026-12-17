// cloud_request from the ITCC Support window (10 Dec 2026, the owner: the Mikroserv IT Support app "should have the option of add
// computer to mikroserv cloud for approval"): status answers how this PC stands as the agent last heard it (pending / active /
// blocked, and whether it asked to join Mikroserv cloud); join sends POST /agent/v1/cloud-request (signed by this PC) with who asks,
// so the owners are told, and remembers it. Joining changes nothing on the PC: it still waits until a technician approves it.
using Itcc.Agent.Api;
using Itcc.Shared.Config;
using Itcc.Shared.Helper;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Sessions;

public sealed class CloudJoin(ApiClient api, SettingsStore settings, ILogger logger)
{
    public async Task<HelperMessage> AnswerAsync(HelperPipeServer helper, HelperMessage request, CancellationToken ct)
    {
        HelperMessage State()
        {
            var s = settings.Snapshot();
            return new HelperMessage { Type = HelperTypes.CloudState, Id = request.Id, DeviceStatus = s.DeviceStatus ?? DeviceStatuses.Pending, Cloud = s.CloudRequested == true };
        }
        HelperMessage Fail(string text) => new() { Type = HelperTypes.CloudState, Id = request.Id, Error = text };
        if (request.Action != CloudActions.Join) return State();
        ApiResult r;
        try
        {
            r = await api.PostCloudRequestAsync(new CloudRequest { Person = request.Person, Contact = request.Contact, Note = request.Note }, ct);
        }
        catch (ServerUnavailableException e)
        {
            logger.LogWarning("Mikroserv cloud request not sent: {Error}", e.Message);
            return Fail("The server cannot be reached right now. Please check the internet connection and try again.");
        }
        catch (InvalidOperationException)
        {
            return Fail("This computer is not registered yet.");
        }
        if (!r.IsSuccess)
        {
            logger.LogWarning("Mikroserv cloud request refused: {Status} {Code}", r.Status, r.Error?.Code);
            return Fail(r.Status switch
            {
                404 => "The server does not take this request yet.",
                409 => "This computer cannot be added (it is blocked or retired).",
                429 => "This computer asked already. Please wait an hour before asking again.",
                _ => "The server could not do that right now. Please try again later.",
            });
        }
        settings.Update(s => s.CloudRequested = true);
        logger.LogInformation("Asked to be added to Mikroserv cloud (session {Session})", helper.Session.SessionId);
        return State();
    }
}
