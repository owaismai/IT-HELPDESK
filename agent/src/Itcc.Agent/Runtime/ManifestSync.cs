// Keeps the server's signed tool manifest: pins the server's signing key the first time (GET /agent/v1/signing-key over
// TLS), then fetches and checks the manifest whenever the heartbeat names a new version. A manifest that fails the check
// is refused and logged; only a good one is stored. The tool runner reads the stored copy (Tools/ManifestStore) and asks
// for a fresh one (RefreshAsync) when a job names a tool version the stored copy does not list yet.
using System.Text.Json;
using Itcc.Agent.Api;
using Itcc.Shared;
using Itcc.Shared.Config;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Runtime;

public sealed class ManifestSync(ApiClient api, SettingsStore settings, string manifestFile, IClock clock, ILogger logger)
{
    /// <summary>After a failed fetch or check, wait this long before trying the same version again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);
    private DateTimeOffset? _lastFailure;
    private long? _lastFailedVersion;

    public string? LastError { get; private set; }

    /// <summary>
    /// Pins the server signing key when none is pinned yet. Trust on first use over TLS; a technician can also pass the
    /// expected key id at enrolment. Returns true when a key is pinned (now or before).
    /// </summary>
    public static async Task<bool> TryPinSigningKeyAsync(ApiClient api, SettingsStore settings, string? expectKeyId, ILogger logger, CancellationToken ct, RetryOptions? retry = null)
    {
        var current = settings.Snapshot();
        if (!string.IsNullOrEmpty(current.SigningKeyPem) && !string.IsNullOrEmpty(current.SigningKeyId)) return true;
        SigningKeyResponse key;
        try
        {
            key = await api.GetSigningKeyAsync(ct, retry);
        }
        catch (Exception e) when (e is ApiException or ServerUnavailableException)
        {
            logger.LogWarning("Could not fetch the server's signing key yet ({Error}); it will be pinned later", e.Message);
            return false;
        }
        if (key.Alg != ManifestVerifier.Algorithm)
        {
            logger.LogWarning("The server's signing key uses {Alg}, not {Expected}; not pinned (manifests stay refused)", key.Alg, ManifestVerifier.Algorithm);
            return false;
        }
        if (expectKeyId is not null && key.KeyId != expectKeyId)
            throw new InvalidOperationException($"The server's signing key id is {key.KeyId}, not the expected {expectKeyId}. Not pinned: check the server address.");
        try
        {
            using var check = new ManifestVerifier(key.PublicKeyPem, key.KeyId);
        }
        catch (ArgumentException e)
        {
            logger.LogWarning("The server's signing key is not usable ({Error}); not pinned", e.Message);
            return false;
        }
        // The server's key id is sha256(SPKI DER)[0..16] (signer.js keyIdOf); a key that does not match its id is not pinned.
        var computed = ManifestVerifier.KeyIdOf(key.PublicKeyPem);
        if (computed != key.KeyId)
        {
            logger.LogWarning("The server's signing key id {KeyId} does not match its key ({Computed}); not pinned", key.KeyId, computed);
            return false;
        }
        settings.Update(s => { s.SigningKeyId = key.KeyId; s.SigningKeyPem = key.PublicKeyPem; });
        logger.LogInformation("Pinned the server's manifest signing key {KeyId}", key.KeyId);
        return true;
    }

    /// <summary>Fetches and checks the manifest when <paramref name="serverVersion"/> is new. Returns true when a good manifest is stored.</summary>
    public async Task<bool> SyncAsync(long? serverVersion, CancellationToken ct)
    {
        var s = settings.Snapshot();
        if (serverVersion is null) return false;
        if (s.ManifestVersion == serverVersion && File.Exists(manifestFile)) return false;
        if (_lastFailedVersion == serverVersion && _lastFailure is { } failed && clock.UtcNow - failed < RetryAfterFailure) return false;
        return await FetchAndStoreAsync(serverVersion, ct);
    }

    /// <summary>
    /// Fetches and checks the manifest now, whatever version is stored (the tool runner calls this once when a job names a
    /// tool version the stored manifest does not list). Returns true when a good manifest is stored.
    /// </summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        try
        {
            return await FetchAndStoreAsync(null, ct);
        }
        catch (ServerUnavailableException e)
        {
            return Fail(null, e.Message);
        }
    }

    private async Task<bool> FetchAndStoreAsync(long? serverVersion, CancellationToken ct)
    {
        if (!await TryPinSigningKeyAsync(api, settings, null, logger, ct)) return Fail(serverVersion, "no pinned server signing key");
        var s = settings.Snapshot();
        System.Text.Json.Nodes.JsonObject manifest;
        try
        {
            manifest = await api.GetManifestAsync(ct);
        }
        catch (ApiException e) when (e is not DeviceRetiredException)
        {
            return Fail(serverVersion, e.Message);
        }
        using var verifier = new ManifestVerifier(s.SigningKeyPem!, s.SigningKeyId!);
        var check = verifier.Verify(manifest);
        if (!check.Ok) return Fail(serverVersion, $"manifest refused: {check.Error}");

        AtomicFile.WriteAllText(manifestFile, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var version = manifest["version"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<long>(out var n) ? n : serverVersion;
        settings.Update(x => { x.ManifestVersion = version; x.ManifestCheckedAt = clock.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture); });
        LastError = null;
        logger.LogInformation("Manifest version {Version} checked and stored", version);
        return true;
    }

    private bool Fail(long? version, string error)
    {
        _lastFailure = clock.UtcNow;
        _lastFailedVersion = version;
        LastError = error;
        logger.LogWarning("Manifest version {Version} not accepted: {Error}", version, error);
        return false;
    }
}
