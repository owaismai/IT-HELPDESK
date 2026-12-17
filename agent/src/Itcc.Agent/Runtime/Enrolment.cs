// `itcc-agent enrol --code XXXX-XXXX --server https://...`: makes the device key (if there is none), tells the server
// who this PC is with the one-time code a technician gave, stores the device id it gets back and pins the server's
// manifest signing key. The PC then waits (pending) until a technician approves it.
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Agent.Keys;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed record EnrolOutcome(long DeviceId, string Status, bool SigningKeyPinned);

public sealed class Enrolment(ApiClient api, SettingsStore settings, IKeyStore keys, IMachineIdentity machine, ILogger logger)
{
    private static readonly System.Text.RegularExpressions.Regex HostnamePattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$");

    /// <param name="code">The one-time code ("ABCD-EFGH").</param>
    /// <param name="expectKeyId">Optional: the signing key id the technician expects; enrolment stops if the server names another.</param>
    public Task<EnrolOutcome> RunAsync(string code, string? expectKeyId, CancellationToken ct, RetryOptions? retry = null) =>
        RunAsync(code, null, expectKeyId, ct, retry);

    /// <param name="ask">Instead of a code (10 Dec 2026): the PC asks to be added; it stays pending until a technician approves it.</param>
    public async Task<EnrolOutcome> RunAsync(string? code, EnrolAsk? ask, string? expectKeyId, CancellationToken ct, RetryOptions? retry = null)
    {
        if ((code is null) == (ask is null)) throw new ArgumentException("an enrolment code or a request, one of them");
        var hostname = machine.Hostname;
        if (!HostnamePattern.IsMatch(hostname))
            throw new InvalidOperationException($"This PC's name '{hostname}' has characters the server does not accept (letters, digits, '.', '_', '-' only).");

        keys.LoadOrCreate();                     // made now if this PC has no key yet
        var request = new EnrolRequest
        {
            Code = code?.Trim(),
            Request = ask,
            Hostname = hostname,
            BiosSerial = machine.BiosSerial,
            Macs = machine.Macs.ToList(),
            Os = new OsIdentity { Edition = machine.OsEdition, Build = machine.OsBuild },
            AgentVersion = AgentInfo.Version,
            PubkeyPem = keys.PublicKeyPem(),
            KeyType = keys.KeyType,
        };
        logger.LogInformation("Enrolling {Hostname} (BIOS serial {Serial}, {MacCount} network cards, {Edition} {Build}) with key type {KeyType}",
            hostname, request.BiosSerial.Length == 0 ? "(not readable)" : request.BiosSerial, request.Macs.Count, request.Os.Edition, request.Os.Build, keys.KeyType);

        EnrolResponse answer;
        try
        {
            answer = await api.EnrolAsync(request, ct, retry);
        }
        catch (ApiException e) when (e.Code == "code_invalid")
        {
            throw new InvalidOperationException("The server refused the enrolment code (unknown, expired, used up, locked or for another PC). Ask a technician for a new one.", e);
        }
        if (answer.DeviceId <= 0) throw new InvalidOperationException("The server accepted the enrolment but gave no device id.");
        var status = answer.DeviceStatus ?? DeviceStatuses.Pending;
        settings.Update(s =>
        {
            s.DeviceId = answer.DeviceId;
            s.KeyType = keys.KeyType;
            s.DeviceStatus = status;
            s.EnrolledAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            s.RetiredAt = null;
            if (ask is not null) s.CloudRequested = ask.Cloud;
        });
        logger.LogInformation("Enrolled: device id {DeviceId}, status {Status}", answer.DeviceId, status);

        var pinned = await ManifestSync.TryPinSigningKeyAsync(api, settings, expectKeyId, logger, ct, retry);
        return new EnrolOutcome(answer.DeviceId, status, pinned);
    }
}
