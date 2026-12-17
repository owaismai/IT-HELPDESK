// ITCC Host's swap/rollback rule as a pure function: pending -> switch; heartbeat after the switch -> keep;
// 5 minutes without one -> roll back; plus the 5/30/60 s restart delays and the version-name check.
using Itcc.Host;

namespace Itcc.Agent.Tests;

public class HostDecisionTests
{
    private const long Now = 1_760_000_000;

    [Fact]
    public void Pending_version_with_a_build_is_switched_to()
    {
        var s = new HostSnapshot(new CurrentVersion("0.3.0"), "0.3.1", PendingExeExists: true, HeartbeatAt: Now - 10, Now);
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(s));
    }

    [Fact]
    public void Pending_version_without_a_build_or_equal_to_current_is_rejected()
    {
        Assert.Equal(HostAction.RejectPending, HostDecision.Decide(new HostSnapshot(new CurrentVersion("0.3.0"), "0.3.1", false, null, Now)));
        Assert.Equal(HostAction.RejectPending, HostDecision.Decide(new HostSnapshot(new CurrentVersion("0.3.0"), "0.3.0", true, null, Now)));
    }

    [Fact]
    public void Fresh_heartbeat_after_the_switch_commits()
    {
        var current = new CurrentVersion("0.3.1", "0.3.0", SwitchedAt: Now - 90, Trial: true);
        Assert.Equal(HostAction.Commit, HostDecision.Decide(new HostSnapshot(current, null, false, HeartbeatAt: Now - 20, Now)));
    }

    [Fact]
    public void Old_heartbeat_during_the_trial_waits_then_rolls_back_after_five_minutes()
    {
        var current = new CurrentVersion("0.3.1", "0.3.0", SwitchedAt: Now - 120, Trial: true);
        // The heartbeat file is from the old version (before the switch): not proof.
        Assert.Equal(HostAction.Run, HostDecision.Decide(new HostSnapshot(current, null, false, HeartbeatAt: Now - 200, Now)));
        var late = current with { SwitchedAt = Now - 300 };
        Assert.Equal(HostAction.Rollback, HostDecision.Decide(new HostSnapshot(late, null, false, HeartbeatAt: Now - 400, Now)));
        Assert.Equal(HostAction.Rollback, HostDecision.Decide(new HostSnapshot(late, null, false, HeartbeatAt: null, Now)));
    }

    [Fact]
    public void Trial_without_a_previous_version_keeps_running_and_settled_versions_just_run()
    {
        var first = new CurrentVersion("0.3.0", null, SwitchedAt: Now - 3600, Trial: true);
        Assert.Equal(HostAction.Run, HostDecision.Decide(new HostSnapshot(first, null, false, null, Now)));
        Assert.Equal(HostAction.Run, HostDecision.Decide(new HostSnapshot(new CurrentVersion("0.3.0"), null, false, null, Now)));
        Assert.Equal(HostAction.Wait, HostDecision.Decide(new HostSnapshot(null, null, false, null, Now)));
    }

    [Fact]
    public void Pending_version_waits_for_the_running_agent_to_end_within_the_grace()
    {
        // sys.agent_update wrote pending.json and is still reporting its result: the agent is left to end by itself.
        var current = new CurrentVersion("0.3.0");
        Assert.Equal(HostAction.WaitForAgentExit, HostDecision.Decide(new HostSnapshot(current, "0.3.1", true, null, Now, ChildRunning: true, PendingAt: Now - 10)));
        // It ended (exit code 75): switch now.
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(new HostSnapshot(current, "0.3.1", true, null, Now, ChildRunning: false, PendingAt: Now - 10)));
        // It did not end within 2 minutes: switch anyway (the agent is stopped).
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(new HostSnapshot(current, "0.3.1", true, null, Now, ChildRunning: true, PendingAt: Now - 120)));
        // A pending.json of unknown age (an old host's snapshot) switches at once, as before.
        Assert.Equal(HostAction.SwitchToPending, HostDecision.Decide(new HostSnapshot(current, "0.3.1", true, null, Now, ChildRunning: true)));
        // An unusable pending version is still rejected at once.
        Assert.Equal(HostAction.RejectPending, HostDecision.Decide(new HostSnapshot(current, "0.3.1", false, null, Now, ChildRunning: true, PendingAt: Now)));
    }

    [Fact]
    public void The_update_exit_code_is_the_agents()
    {
        Assert.Equal(75, HostDecision.UpdateExitCode);
        Assert.Equal(Itcc.Agent.Runtime.AgentExitCodes.UpdatePending, HostDecision.UpdateExitCode);
        Assert.Equal(TimeSpan.FromMinutes(2), HostDecision.ExitGrace);
    }

    [Fact]
    public void Restart_delays_are_5_30_then_60_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), HostDecision.RestartDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(30), HostDecision.RestartDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(60), HostDecision.RestartDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(60), HostDecision.RestartDelay(9));
    }

    [Theory]
    [InlineData("0.3.0", true)]
    [InlineData("0.4.0-beta1", true)]
    [InlineData("..", false)]
    [InlineData("0.3.0/../x", false)]
    [InlineData("", false)]
    [InlineData("C:\\x", false)]
    public void Only_plain_version_names_are_used_as_folders(string version, bool ok) => Assert.Equal(ok, HostWorker.IsPlainVersion(version));
}
