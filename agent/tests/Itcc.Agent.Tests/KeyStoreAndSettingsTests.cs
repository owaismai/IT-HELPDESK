// The developer key store keeps one P-256 key across restarts (file mode 0600 off Windows), and the agent's settings
// file round-trips, uses snake_case names, and keeps server intervals within safe bounds.
using System.Security.Cryptography;
using System.Text;
using Itcc.Agent.Keys;
using Itcc.Shared.Config;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Tests;

public class KeyStoreAndSettingsTests
{
    [Fact]
    public void Plain_file_key_store_round_trip()
    {
        using var dir = new TempDir();
        var store = new PlainFileKeyStore(dir.Combine("keys"), NullLogger.Instance);
        Assert.False(store.Exists());
        var key = store.LoadOrCreate();
        Assert.Equal(256, key.KeySize);
        Assert.Equal("software", store.KeyType);
        var pem = store.PublicKeyPem();
        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", pem);
        Assert.Equal(pem, File.ReadAllText(dir.Combine("keys", "device.pub")));

        var again = new PlainFileKeyStore(dir.Combine("keys"), NullLogger.Instance);
        Assert.True(again.Exists());
        Assert.Equal(pem, again.PublicKeyPem());
        var data = Encoding.UTF8.GetBytes("hello");
        var sig = again.LoadOrCreate().SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var pub = ECDsa.Create();
        pub.ImportFromPem(pem);
        Assert.True(pub.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.Combine("keys", "device.key")));
        again.Delete();
        Assert.False(again.Exists());
    }

    [Fact]
    public void Dpapi_store_is_refused_off_windows()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        Assert.Throws<PlatformNotSupportedException>(() => KeyStores.Create("dpapi", dir.Path, NullLogger.Instance));
        Assert.Throws<ArgumentException>(() => KeyStores.Create("tpm-later", dir.Path, NullLogger.Instance));
    }

    [Fact]
    public void Settings_round_trip_in_snake_case()
    {
        using var dir = new TempDir();
        var file = dir.Combine("state", "agent.json");
        var store = new SettingsStore(file);
        Assert.False(store.Snapshot().IsEnrolled);
        store.Update(s => { s.ServerUrl = "https://itcc.example"; s.DeviceId = 12; s.KeyType = "software"; s.DeviceStatus = "pending"; });
        var text = File.ReadAllText(file);
        Assert.Contains("\"server_url\"", text);
        Assert.Contains("\"device_id\": 12", text);
        Assert.Contains("\"heartbeat_s\": 60", text);
        var loaded = SettingsStore.Load(file)!;
        Assert.Equal(12, loaded.DeviceId);
        Assert.Equal(25, loaded.PollWaitS);
        Assert.True(new SettingsStore(file).Snapshot().IsEnrolled);
    }

    [Fact]
    public void Server_intervals_are_kept_within_bounds()
    {
        var s = new AgentSettings();
        Assert.False(s.ApplyServerConfig(new AgentConfig { HeartbeatS = 60, PollWaitS = 25 }));
        Assert.True(s.ApplyServerConfig(new AgentConfig { HeartbeatS = 1, PollWaitS = 0 }));
        Assert.Equal(15, s.HeartbeatS);
        Assert.Equal(5, s.PollWaitS);
        s.ApplyServerConfig(new AgentConfig { HeartbeatS = 100000 });
        Assert.Equal(3600, s.HeartbeatS);
        Assert.False(s.ApplyServerConfig(null));
    }
}
