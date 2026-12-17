// The small "how is the PC right now" block sent with every heartbeat: uptime, who is logged on, battery, whether a
// reboot is pending. Anything not measured is left null (and so left out of the JSON).
using Itcc.Shared.Protocol;

namespace Itcc.Agent.Inventory;

public interface IStatusProvider
{
    HeartbeatStatus Current();
}

/// <summary>Non-Windows systems: uptime only.</summary>
public sealed class BasicStatusProvider : IStatusProvider
{
    public HeartbeatStatus Current() => new()
    {
        UptimeS = Environment.TickCount64 / 1000,
        AgentVersion = AgentInfo.Version,
    };
}

/// <summary>Tests: a status chosen by the test.</summary>
public sealed class FixedStatusProvider(HeartbeatStatus status) : IStatusProvider
{
    public HeartbeatStatus Current() => status;
}
