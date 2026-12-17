// Phase 2: which key store an enrolment uses (TPM when asked for and it works, else DPAPI, never a switch after enrolment),
// the public key PEM a TPM key gives (built from CNG's ECCPUBLIC blob when the provider will not export parameters; a software
// key stands in for the TPM one, as Linux has no TPM), the start-up key check, and the battery-aware heartbeat interval.
using System.Buffers.Binary;
using System.Security.Cryptography;
using Itcc.Agent.Inventory;
using Itcc.Agent.Keys;
using Itcc.Agent.Runtime;
using Itcc.Shared.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Tests;

public class TpmKeyAndHeartbeatTests
{
    private static readonly Func<(bool, string?)> TpmWorks = () => (true, null);
    private static readonly Func<(bool, string?)> NoTpm = () => (false, "NTE_DEVICE_NOT_FOUND");
    private static readonly Func<(bool, string?)> MustNotProbe = () => throw new InvalidOperationException("the TPM was probed although it was not asked for");

    [Fact]
    public void Tpm_is_used_when_asked_for_and_available_else_DPAPI_says_why()
    {
        var tpm = KeyStores.Choose("tpm", false, null, null, isWindows: true, TpmWorks);
        Assert.Equal("tpm", tpm.KeyType);
        Assert.Contains("--key tpm", tpm.Reason);

        var fallback = KeyStores.Choose("tpm", false, null, null, isWindows: true, NoTpm);
        Assert.Equal("dpapi", fallback.KeyType);
        Assert.Contains("TPM provider is not available (NTE_DEVICE_NOT_FOUND): using DPAPI", fallback.Reason);

        // key_type "tpm" preset in the settings (an installer) asks for the TPM too.
        Assert.Equal("tpm", KeyStores.Choose(null, false, "tpm", null, isWindows: true, TpmWorks).KeyType);
        // Not asked for: DPAPI, and the TPM is not even probed.
        Assert.Equal("dpapi", KeyStores.Choose(null, false, null, null, isWindows: true, MustNotProbe).KeyType);
        Assert.Equal("dpapi", KeyStores.Choose("dpapi", false, "tpm", null, isWindows: true, MustNotProbe).KeyType);
        Assert.Equal("software", KeyStores.Choose(null, true, null, null, isWindows: false, MustNotProbe).KeyType);
    }

    [Fact]
    public void An_enrolled_PC_keeps_its_key_type_and_bad_requests_are_refused()
    {
        Assert.Equal("tpm", KeyStores.Choose(null, false, "tpm", "tpm", isWindows: true, MustNotProbe).KeyType);
        Assert.Equal("dpapi", KeyStores.Choose("dpapi", false, "dpapi", "dpapi", isWindows: true, MustNotProbe).KeyType);
        var e = Assert.Throws<ArgumentException>(() => KeyStores.Choose("tpm", false, "dpapi", "dpapi", isWindows: true, TpmWorks));
        Assert.Contains("enrolled with a dpapi key; enrolling again with a tpm key is not allowed", e.Message);
        Assert.Throws<ArgumentException>(() => KeyStores.Choose(null, true, "tpm", "tpm", isWindows: true, TpmWorks));
        Assert.Throws<ArgumentException>(() => KeyStores.Choose("yubikey", false, null, null, isWindows: true, TpmWorks));
        Assert.Throws<ArgumentException>(() => KeyStores.Choose("tpm", true, null, null, isWindows: true, TpmWorks));
        Assert.Throws<PlatformNotSupportedException>(() => KeyStores.Choose("tpm", false, null, null, isWindows: false, TpmWorks));
        if (!OperatingSystem.IsWindows())
        {
            using var dir = new TempDir();
            Assert.Throws<PlatformNotSupportedException>(() => KeyStores.Create("tpm", dir.Path, NullLogger.Instance));
        }
    }

    /// <summary>A BCRYPT_ECCPUBLIC_BLOB as CNG exports it: "ECS1", 32, X, Y.</summary>
    private static byte[] EccPublicBlob(ECDsa key)
    {
        var p = key.ExportParameters(includePrivateParameters: false);
        var blob = new byte[8 + 64];
        BinaryPrimitives.WriteInt32LittleEndian(blob, 0x31534345);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(4), 32);
        p.Q.X!.CopyTo(blob, 8);
        p.Q.Y!.CopyTo(blob, 40);
        return blob;
    }

    [Fact]
    public void Public_key_from_the_ECC_blob_is_the_same_SPKI_PEM_the_server_stores()
    {
        using var standIn = ECDsa.Create(ECCurve.NamedCurves.nistP256);     // stands in for the TPM key
        var pem = KeyStores.PublicPemFromEccPublicBlob(EccPublicBlob(standIn));
        Assert.Equal(standIn.ExportSubjectPublicKeyInfoPem(), pem);
        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", pem);
        Assert.EndsWith("-----END PUBLIC KEY-----", pem.TrimEnd());

        // The server's check (enrol: a P-256 key) and a signature made with the private half both hold.
        using var server = ECDsa.Create();
        server.ImportFromPem(pem);
        Assert.Equal(256, server.KeySize);
        var message = "POST\n/agent/v1/heartbeat\nabc\n1\nnonce"u8.ToArray();
        var sig = standIn.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(server.VerifyData(message, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var wrongMagic = EccPublicBlob(standIn);
        wrongMagic[0] = 0;
        Assert.Throws<CryptographicException>(() => KeyStores.PublicPemFromEccPublicBlob(wrongMagic));
        Assert.Throws<CryptographicException>(() => KeyStores.PublicPemFromEccPublicBlob(new byte[40]));
    }

    [Fact]
    public void Start_up_key_check_names_a_missing_or_unreadable_key_and_never_makes_one()
    {
        using var dir = new TempDir();
        var store = new PlainFileKeyStore(dir.Combine("keys"), NullLogger.Instance);
        Assert.Equal("the software device key is missing: this PC must be enrolled again (uninstall, then enrol with a new code)", KeyStores.Check(store));
        Assert.False(store.Exists());                                        // the check made nothing
        store.LoadOrCreate();
        Assert.Null(KeyStores.Check(store));
        File.WriteAllBytes(dir.Combine("keys", "device.key"), [1, 2, 3]);
        var broken = new PlainFileKeyStore(dir.Combine("keys"), NullLogger.Instance);
        Assert.StartsWith("the software device key cannot be opened: CryptographicException", KeyStores.Check(broken));

        var file = dir.Combine("state", "key_problem.txt");
        StateFiles.WriteKeyProblem(file, "the tpm device key cannot be opened: TPM cleared");
        Assert.EndsWith(" the tpm device key cannot be opened: TPM cleared", StateFiles.ReadKeyProblem(file));
        StateFiles.WriteKeyProblem(file, null);
        Assert.Null(StateFiles.ReadKeyProblem(file));
    }

    // ---- heartbeat ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Heartbeat_waits_120_s_on_battery_and_the_configured_interval_otherwise()
    {
        HeartbeatStatus On(bool? charging) => new() { Battery = new BatteryState { Percent = 50, Charging = charging } };
        Assert.Equal(TimeSpan.FromSeconds(120), Heartbeat.IntervalFor(60, On(false)));
        Assert.Equal(TimeSpan.FromSeconds(60), Heartbeat.IntervalFor(60, On(true)));
        Assert.Equal(TimeSpan.FromSeconds(60), Heartbeat.IntervalFor(60, On(null)));             // on mains, not charging: unknown
        Assert.Equal(TimeSpan.FromSeconds(60), Heartbeat.IntervalFor(60, new HeartbeatStatus()));  // no battery (a desktop)
        Assert.Equal(TimeSpan.FromSeconds(60), Heartbeat.IntervalFor(60, null));
        Assert.Equal(TimeSpan.FromSeconds(300), Heartbeat.IntervalFor(300, On(false)));          // never faster than the server's
    }

    [Theory]
    [InlineData(false, 120)]
    [InlineData(true, 60)]
    public async Task Heartbeat_loop_uses_the_battery_state_it_just_sent(bool charging, int expectedS)
    {
        using var rig = new AgentRig();
        await rig.EnrolActiveAsync();
        using var stop = new CancellationTokenSource();
        var waits = new List<TimeSpan>();
        var status = new FixedStatusProvider(new HeartbeatStatus { UptimeS = 5, Battery = new BatteryState { Percent = 40, Charging = charging } });
        var heartbeat = new Heartbeat(rig.Parts.Api, rig.Parts.Settings, rig.Parts.Inventory, status, rig.Parts.State, rig.Parts.Manifest,
            Itcc.Shared.SystemClock.Instance, NullLogger.Instance, (wait, _) => { waits.Add(wait); stop.Cancel(); return Task.CompletedTask; });
        await heartbeat.RunAsync(stop.Token);
        Assert.Equal([TimeSpan.FromSeconds(expectedS)], waits);
        var sent = rig.Server.RequestsTo("/agent/v1/heartbeat").Last().Json!;
        Assert.Equal(charging, (bool)sent["status"]!["battery"]!["charging"]!);
    }
}
