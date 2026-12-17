// Where the PC's own signing key lives. The device key (ECDSA P-256) proves to the server that a request comes from this
// PC; it is made on the PC at enrolment and never leaves it (only the public half is sent).
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Keys;

public interface IKeyStore
{
    /// <summary>What the server is told at enrolment: tpm | dpapi | software.</summary>
    string KeyType { get; }
    bool Exists();
    /// <summary>The device key; made and saved the first time.</summary>
    ECDsa LoadOrCreate();
    /// <summary>The public half as SPKI PEM ("BEGIN PUBLIC KEY"), what the server stores.</summary>
    string PublicKeyPem();
    void Delete();
}

public static class KeyStores
{
    public const string Dpapi = "dpapi";
    public const string Software = "software";
    public const string Tpm = "tpm";

    /// <summary>
    /// The store for a key type. Windows uses the TPM (when chosen at enrolment) or DPAPI (machine scope); the plain-file store
    /// exists only for developer runs on other systems and must be asked for (--insecure-dev-key).
    /// </summary>
    public static IKeyStore Create(string keyType, string keysDir, ILogger logger)
    {
        switch (keyType)
        {
            case Dpapi when OperatingSystem.IsWindows():
                return new DpapiKeyStore(keysDir);
            case Tpm when OperatingSystem.IsWindows():
                return new TpmKeyStore(keysDir);
            case Dpapi or Tpm:
                throw new PlatformNotSupportedException($"A {keyType} key needs Windows. On a developer machine use --insecure-dev-key.");
            case Software:
                return new PlainFileKeyStore(keysDir, logger);
            default:
                throw new ArgumentException($"unknown key type '{keyType}'", nameof(keyType));
        }
    }

    /// <summary>Which key store a new enrolment uses, and why (logged and printed).</summary>
    public sealed record Choice(string KeyType, string Reason);

    /// <summary>
    /// Picks the key store for an enrolment. An enrolled PC keeps its key type. --insecure-dev-key = the plain file. Otherwise
    /// the TPM when it is asked for (--key tpm, or key_type "tpm" already in the settings) and its provider opens, else DPAPI.
    /// </summary>
    /// <param name="requested">--key tpm|dpapi, or null.</param>
    /// <param name="settingsKeyType">key_type in state\agent.json (an installer may preset "tpm").</param>
    /// <param name="enrolledKeyType">The key type of an existing enrolment, or null.</param>
    /// <param name="tpmAvailable">Opens the TPM provider (TpmKeyStore.ProviderAvailable on Windows).</param>
    public static Choice Choose(string? requested, bool insecureDevKey, string? settingsKeyType, string? enrolledKeyType, bool isWindows,
        Func<(bool Available, string? Why)> tpmAvailable)
    {
        if (requested is not null && requested is not (Tpm or Dpapi))
            throw new ArgumentException($"--key must be tpm or dpapi, not '{requested}'");
        if (insecureDevKey && requested is not null) throw new ArgumentException("--key and --insecure-dev-key do not go together");
        if (enrolledKeyType is not null)
        {
            var asked = insecureDevKey ? Software : requested;
            if (asked is not null && asked != enrolledKeyType)
                throw new ArgumentException($"This PC was enrolled with a {enrolledKeyType} key; enrolling again with a {asked} key is not allowed. Uninstall first.");
            return new Choice(enrolledKeyType, $"this PC is enrolled with a {enrolledKeyType} key");
        }
        if (insecureDevKey) return new Choice(Software, "--insecure-dev-key: a plain key file (developer machines only)");
        if (!isWindows) throw new PlatformNotSupportedException("This is not Windows, so the key cannot be kept in the TPM or protected with DPAPI. For a developer run add --insecure-dev-key.");
        var wantTpm = requested == Tpm || (requested is null && settingsKeyType == Tpm);
        if (!wantTpm) return new Choice(Dpapi, requested == Dpapi ? "--key dpapi" : "DPAPI (machine scope), the default; --key tpm keeps the key in the TPM");
        var (available, why) = tpmAvailable();
        var askedBy = requested == Tpm ? "--key tpm" : "key_type tpm in the settings";
        return available
            ? new Choice(Tpm, $"{askedBy}: the key is made in the TPM (non-exportable)")
            : new Choice(Dpapi, $"{askedBy}, but the TPM provider is not available ({why}): using DPAPI instead");
    }

    /// <summary>
    /// Whether an enrolled PC's key can be used: null = yes; otherwise why not (missing, the TPM gone or cleared, DPAPI blob
    /// unreadable). Never makes a key.
    /// </summary>
    public static string? Check(IKeyStore store)
    {
        try
        {
            if (!store.Exists()) return $"the {store.KeyType} device key is missing: this PC must be enrolled again (uninstall, then enrol with a new code)";
            var key = store.LoadOrCreate();
            return key.KeySize == 256 ? null : $"the {store.KeyType} device key is not a P-256 key";
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
        {
            return $"the {store.KeyType} device key cannot be opened: {e.GetType().Name}: {e.Message.Trim()}";
        }
    }

    internal static ECDsa NewP256() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    internal static string PublicPem(ECDsa key) => key.ExportSubjectPublicKeyInfoPem();

    /// <summary>
    /// SPKI PEM from a CNG BCRYPT_ECCPUBLIC_BLOB of a P-256 key: magic "ECS1" (0x31534345), the key length (32), then X and Y.
    /// </summary>
    public static string PublicPemFromEccPublicBlob(ReadOnlySpan<byte> blob)
    {
        const int EcdsaP256PublicMagic = 0x31534345;
        if (blob.Length != 8 + 64) throw new CryptographicException($"an ECC public blob of {blob.Length} bytes is not a P-256 key");
        var magic = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(blob);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(blob[4..]);
        if (magic != EcdsaP256PublicMagic || length != 32) throw new CryptographicException("the ECC public blob is not an ECDSA P-256 public key");
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = blob.Slice(8, 32).ToArray(), Y = blob.Slice(40, 32).ToArray() },
        });
        return key.ExportSubjectPublicKeyInfoPem();
    }
}
