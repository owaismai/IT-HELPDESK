// How long to wait before trying the server again: doubling from 2 s, with random jitter so a whole office does not
// retry in step after an outage, never more than 10 minutes (planning/03_ARCHITECTURE.md 5.3).
namespace Itcc.Agent.Api;

public static class Backoff
{
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Base = TimeSpan.FromSeconds(2);

    /// <summary>Delay before retry number <paramref name="attempt"/> (1 = first retry): between half and all of min(cap, 2 s * 2^(attempt-1)).</summary>
    public static TimeSpan Delay(int attempt, Random random)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 20);
        var ceiling = Math.Min(Cap.TotalMilliseconds, Base.TotalMilliseconds * Math.Pow(2, exponent));
        var ms = ceiling / 2 + random.NextDouble() * ceiling / 2;
        return TimeSpan.FromMilliseconds(ms);
    }
}
