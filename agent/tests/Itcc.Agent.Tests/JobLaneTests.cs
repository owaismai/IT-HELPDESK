// Job lanes (16 Dec 2026): the shared cases (Vectors/job_lanes.json, also run against server/modules/jobs/lanes.js) and the
// JobGate's rules: slots, one run per lane, an exclusive run alone and before anything newer, a lane in arrival order, cancel.
using System.Text.Json.Nodes;
using Itcc.Agent.Tools;

namespace Itcc.Agent.Tests;

public class JobLaneTests
{
    private static readonly JsonObject Cases = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", "job_lanes.json")))!.AsObject();

    [Fact]
    public void The_shared_cases_give_the_same_lanes_as_the_server()
    {
        var cases = Cases["cases"]!.AsArray();
        Assert.True(cases.Count > 20);
        foreach (var c in cases)
        {
            var p = c!["script"] is { } script ? new JsonObject { ["script"] = script.GetValue<string>() } : new JsonObject();
            var want = c["lanes"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            var got = JobLanes.Names(JobLanes.Of(c["tool"]!.GetValue<string>(), c["run_as"]!.GetValue<string>(), p));
            Assert.True(want.SequenceEqual(got), $"{c.ToJsonString()}: got [{string.Join(",", got)}]");
        }
    }

    [Fact]
    public async Task Slots_and_lanes_decide_who_runs()
    {
        var gate = new JobGate(3);
        var install = await gate.EnterAsync(JobLane.Install, CancellationToken.None);
        var plain1 = await gate.EnterAsync(JobLane.None, CancellationToken.None);
        var install2 = gate.EnterAsync(JobLane.Install, CancellationToken.None);
        Assert.False(install2.IsCompleted);                               // one installer at a time
        var desktop = await gate.EnterAsync(JobLane.Desktop, CancellationToken.None);
        var plain2 = gate.EnterAsync(JobLane.None, CancellationToken.None);
        Assert.False(plain2.IsCompleted);                                 // three places taken
        Assert.Equal(3, gate.Running);
        plain1.Dispose();
        (await plain2).Dispose();                                         // the free place goes to the plain run, not the waiting installer
        Assert.False(install2.IsCompleted);
        install.Dispose();
        (await install2).Dispose();
        desktop.Dispose();
        Assert.Equal(0, gate.Running);
    }

    [Fact]
    public async Task An_exclusive_run_waits_for_all_and_nothing_newer_passes_it()
    {
        var gate = new JobGate(3);
        var a = await gate.EnterAsync(JobLane.None, CancellationToken.None);
        var reboot = gate.EnterAsync(JobLane.Exclusive, CancellationToken.None);
        var later = gate.EnterAsync(JobLane.None, CancellationToken.None);
        Assert.False(reboot.IsCompleted);
        Assert.False(later.IsCompleted);                                  // there is a free place, but the exclusive run is first in line
        a.Dispose();
        var r = await reboot;
        Assert.False(later.IsCompleted);                                  // nothing beside it
        r.Dispose();
        (await later).Dispose();
    }

    [Fact]
    public async Task A_cancelled_wait_gives_way_and_a_place_is_given_back_once()
    {
        var gate = new JobGate(2);
        var a = await gate.EnterAsync(JobLane.Install, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var reboot = gate.EnterAsync(JobLane.Exclusive, cts.Token);
        var b = gate.EnterAsync(JobLane.Desktop, CancellationToken.None);
        Assert.False(b.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reboot);
        (await b).Dispose();                                              // no longer held back by the exclusive run
        a.Dispose();
        a.Dispose();                                                      // a second Dispose does not free another place
        Assert.Equal(0, gate.Running);
    }
}
