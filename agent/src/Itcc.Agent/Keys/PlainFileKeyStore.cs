// Developer-only key store: the device key as an unprotected PKCS8 file (mode 0600 where the system supports it).
// Never used on a real office PC; every use is logged as insecure.
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Itcc.Agent.Keys;

public sealed class PlainFileKeyStore(string keysDir, ILogger logger) : IKeyStore
{
    private readonly string _keyFile = Path.Combine(keysDir, "device.key");
    private readonly string _pubFile = Path.Combine(keysDir, "device.pub");
    private ECDsa? _cached;

    public string KeyType => KeyStores.Software;

    public bool Exists() => File.Exists(_keyFile);

    public ECDsa LoadOrCreate()
    {
        if (_cached is not null) return _cached;
        logger.LogWarning("INSECURE: the device key is kept in a plain file ({File}). This is for developer machines only, never an office PC.", _keyFile);
        Directory.CreateDirectory(keysDir);
        var key = KeyStores.NewP256();
        if (File.Exists(_keyFile))
        {
            key.ImportPkcs8PrivateKey(File.ReadAllBytes(_keyFile), out _);
        }
        else
        {
            Shared.AtomicFile.WriteAllBytes(_keyFile, key.ExportPkcs8PrivateKey());
            Shared.AtomicFile.WriteAllText(_pubFile, KeyStores.PublicPem(key));
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (key.KeySize != 256) throw new CryptographicException($"{_keyFile} is not a P-256 key");
        _cached = key;
        return key;
    }

    public string PublicKeyPem() => KeyStores.PublicPem(LoadOrCreate());

    public void Delete()
    {
        _cached?.Dispose();
        _cached = null;
        if (File.Exists(_keyFile)) File.Delete(_keyFile);
        if (File.Exists(_pubFile)) File.Delete(_pubFile);
    }
}
