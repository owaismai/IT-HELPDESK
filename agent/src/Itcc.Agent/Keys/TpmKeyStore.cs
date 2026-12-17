// Windows key store backed by the TPM (Phase 2 hardening): the device key is an ECDSA P-256 key made inside the TPM through
// CNG's "Microsoft Platform Crypto Provider", as a machine key that cannot be exported (only the public half ever leaves the
// TPM), so copying the disk or the ProgramData folder does not copy the key. It is named, not stored in a file: keys\device.pub
// keeps the public half for reference only. Signing goes through ECDsaCng (NCryptSignHash inside the TPM).
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Itcc.Agent.Keys;

[SupportedOSPlatform("windows")]
public sealed class TpmKeyStore(string keysDir, string keyName = TpmKeyStore.DefaultKeyName) : IKeyStore
{
    public const string DefaultKeyName = "GOLDNET-ITCC-device-key";
    public const string ProviderName = "Microsoft Platform Crypto Provider";
    private static readonly CngProvider Provider = new(ProviderName);
    private readonly string _pubFile = Path.Combine(keysDir, "device.pub");
    private ECDsaCng? _cached;

    public string KeyType => KeyStores.Tpm;
    public string KeyName => keyName;

    /// <summary>
    /// Whether a key can really be made in the TPM here: a probe key is created, signs once and is deleted (no TPM, a TPM off in
    /// the firmware, a missing driver or no rights = no, with Windows' reason). Opening the provider alone is not enough: it can
    /// open on a PC without a usable TPM and fail only when a key is made.
    /// </summary>
    public static (bool Available, string? Why) ProviderAvailable()
    {
        var probe = "GOLDNET-ITCC-probe-" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = CngKey.Create(CngAlgorithm.ECDsaP256, probe, new CngKeyCreationParameters
            {
                Provider = Provider, KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.None, KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            });
            try
            {
                using var ecdsa = new ECDsaCng(key);
                ecdsa.SignHash(new byte[32]);
            }
            finally
            {
                key.Delete();
            }
            return (true, null);
        }
        catch (CryptographicException e)
        {
            return (false, $"{ProviderName}: {e.Message.Trim()} (0x{e.HResult:X8})");
        }
    }

    public bool Exists() => CngKey.Exists(keyName, Provider, CngKeyOpenOptions.MachineKey);

    public ECDsa LoadOrCreate()
    {
        if (_cached is not null) return _cached;
        CngKey key;
        if (Exists())
        {
            key = CngKey.Open(keyName, Provider, CngKeyOpenOptions.MachineKey);
        }
        else
        {
            key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
            {
                Provider = Provider,
                KeyUsage = CngKeyUsages.Signing,
                ExportPolicy = CngExportPolicies.None,
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
            });
        }
        var ecdsa = new ECDsaCng(key);
        if (ecdsa.KeySize != 256)
        {
            ecdsa.Dispose();
            throw new CryptographicException($"the TPM key {keyName} is not a P-256 key");
        }
        _cached = ecdsa;
        try
        {
            Directory.CreateDirectory(keysDir);
            Shared.AtomicFile.WriteAllText(_pubFile, PublicPem(ecdsa));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only a copy for people to read; the key itself is in the TPM.
        }
        return ecdsa;
    }

    public string PublicKeyPem() => PublicPem((ECDsaCng)LoadOrCreate());

    public void Delete()
    {
        _cached?.Dispose();
        _cached = null;
        if (Exists())
        {
            using var key = CngKey.Open(keyName, Provider, CngKeyOpenOptions.MachineKey);
            key.Delete();
        }
        if (File.Exists(_pubFile)) File.Delete(_pubFile);
    }

    /// <summary>
    /// The public half as SPKI PEM. The usual export reads the public parameters; if the provider refuses that, the
    /// ECCPUBLIC blob (always exportable, also for a non-exportable key) is turned into the same PEM.
    /// </summary>
    private static string PublicPem(ECDsaCng key)
    {
        try
        {
            return KeyStores.PublicPem(key);
        }
        catch (CryptographicException)
        {
            return KeyStores.PublicPemFromEccPublicBlob(key.Key.Export(CngKeyBlobFormat.EccPublicBlob));
        }
    }
}
