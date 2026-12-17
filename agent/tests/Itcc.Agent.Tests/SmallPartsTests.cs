// Backoff bounds, inventory hashing and "not measured" handling, the command-line parser and the server-address rule.
using System.Text.Json.Nodes;
using Itcc.Agent.Api;
using Itcc.Agent.Inventory;
using Itcc.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itcc.Agent.Tests;

public class SmallPartsTests
{
    [Fact]
    public void Backoff_doubles_with_jitter_and_stops_at_ten_minutes()
    {
        var r = new Random(1);
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            var d = Backoff.Delay(attempt, r);
            var ceiling = Math.Min(600_000, 2000 * Math.Pow(2, attempt - 1));
            Assert.InRange(d.TotalMilliseconds, ceiling / 2, ceiling);
        }
        Assert.True(Backoff.Delay(40, r) <= TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Inventory_hash_is_sha256_of_canonical_json_and_failures_are_not_measured()
    {
        var collectors = new IInventoryCollector[]
        {
            new FixedCollector("os", () => new JsonObject { ["b"] = 2, ["a"] = 1 }),
            new FixedCollector("disks", () => throw new InvalidOperationException("WMI said no")),
        };
        var svc = new InventoryService(collectors, new ManualClock(DateTimeOffset.UnixEpoch), NullLogger.Instance);
        var all = svc.CollectAll(CancellationToken.None);
        Assert.Equal(Sha256.Hex("{\"a\":1,\"b\":2}"), all["os"].Hash);
        Assert.True((bool)all["disks"].Data["not_measured"]!);
        Assert.Contains("WMI said no", (string)all["disks"].Data["reason"]!);
        Assert.Equal(2, svc.Hashes().Count);
    }

    [Fact]
    public void Users_section_that_cannot_be_read_keeps_the_last_copy()
    {
        var fail = false;
        var collectors = new IInventoryCollector[]
        {
            new FixedCollector("users", () => fail ? null : new JsonObject { ["users"] = new JsonArray() }),
        };
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var svc = new InventoryService(collectors, clock, NullLogger.Instance);
        svc.CollectAll(CancellationToken.None);
        var first = svc.Get("users")!.Hash;
        fail = true;
        Assert.False(svc.CollectIfDue(TimeSpan.FromMinutes(15), CancellationToken.None));     // not due yet
        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.True(svc.CollectIfDue(TimeSpan.FromMinutes(15), CancellationToken.None));
        Assert.Equal(first, svc.Get("users")!.Hash);
    }

    [Fact]
    public void Not_windows_sections_say_so()
    {
        var svc = new InventoryService(FakeCollectors.NotMeasuredHere(), SystemClock.Instance, NullLogger.Instance);
        var all = svc.CollectAll(CancellationToken.None);
        Assert.Equal(10, all.Count);
        Assert.All(all.Values, s => Assert.True((bool)s.Data["not_measured"]!));
        Assert.NotNull(all["users"].Data["users"]);
    }

    [Fact]
    public void Command_line_parses_and_refuses_unknown_options()
    {
        var allowed = new HashSet<string> { "code", "server" };
        var flags = new HashSet<string> { "insecure-dev-key" };
        var cl = CommandLine.Parse(["enrol", "--code", "ABCD-EFGH", "--server=https://x", "--insecure-dev-key"], allowed, flags);
        Assert.Equal("enrol", cl.Command);
        Assert.Equal("ABCD-EFGH", cl.Get("code"));
        Assert.Equal("https://x", cl.Get("server"));
        Assert.True(cl.Has("insecure-dev-key"));
        Assert.Equal("run", CommandLine.Parse([], allowed, flags).Command);
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(["enrol", "--cod", "x"], allowed, flags));
        Assert.Throws<ArgumentException>(() => CommandLine.Parse(["enrol", "--code"], allowed, flags));
    }

    [Fact]
    public void Server_address_must_be_https_origin()
    {
        Assert.Equal("https://itcc.example/", ApiClient.CheckServerUrl("https://itcc.example", "prod").ToString());
        Assert.Equal("http://127.0.0.1:8097/", ApiClient.CheckServerUrl("http://127.0.0.1:8097/", "prod").ToString());
        Assert.Throws<ArgumentException>(() => ApiClient.CheckServerUrl("http://itcc.example", "prod"));
        Assert.Equal("http://itcc.lan/", ApiClient.CheckServerUrl("http://itcc.lan", "dev").ToString());
        Assert.Throws<ArgumentException>(() => ApiClient.CheckServerUrl("https://itcc.example/prefix", "prod"));
        Assert.Throws<ArgumentException>(() => ApiClient.CheckServerUrl("ftp://itcc.example", "prod"));
    }
}
