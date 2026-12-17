// Windows key store: the device key (PKCS8) encrypted with DPAPI in machine scope, so only this PC can open it, in
// keys\device.key; the public key in keys\device.pub. Both files are limited to SYSTEM and Administrators.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Itcc.Agent.Keys;

[SupportedOSPlatform("windows")]
public sealed class DpapiKeyStore(string keysDir) : IKeyStore
{
    // Extra entropy so another program using machine-scope DPAPI cannot decrypt the blob by accident.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("GOLDNET ITCC device key v1");
    private readonly string _keyFile = Path.Combine(keysDir, "device.key");
    private readonly string _pubFile = Path.Combine(keysDir, "device.pub");
    private ECDsa? _cached;

    public string KeyType => KeyStores.Dpapi;

    public bool Exists() => File.Exists(_keyFile);

    public ECDsa LoadOrCreate()
    {
        if (_cached is not null) return _cached;
        Directory.CreateDirectory(keysDir);
        RestrictToSystemAndAdmins(new DirectoryInfo(keysDir));
        var key = KeyStores.NewP256();
        if (File.Exists(_keyFile))
        {
            var pkcs8 = ProtectedData.Unprotect(File.ReadAllBytes(_keyFile), Entropy, DataProtectionScope.LocalMachine);
            try { key.ImportPkcs8PrivateKey(pkcs8, out _); }
            finally { CryptographicOperations.ZeroMemory(pkcs8); }
        }
        else
        {
            var pkcs8 = key.ExportPkcs8PrivateKey();
            try { Shared.AtomicFile.WriteAllBytes(_keyFile, ProtectedData.Protect(pkcs8, Entropy, DataProtectionScope.LocalMachine)); }
            finally { CryptographicOperations.ZeroMemory(pkcs8); }
            Shared.AtomicFile.WriteAllText(_pubFile, KeyStores.PublicPem(key));
        }
        RestrictToSystemAndAdmins(new FileInfo(_keyFile));
        if (File.Exists(_pubFile)) RestrictToSystemAndAdmins(new FileInfo(_pubFile));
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

    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>Full control for SYSTEM and Administrators only; inherited entries (Users, ...) removed.</summary>
    private static void RestrictToSystemAndAdmins(FileSystemInfo item)
    {
        if (item is DirectoryInfo dir)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { System, Admins })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            dir.SetAccessControl(security);
        }
        else if (item is FileInfo file)
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { System, Admins })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            }
            file.SetAccessControl(security);
        }
    }
}
