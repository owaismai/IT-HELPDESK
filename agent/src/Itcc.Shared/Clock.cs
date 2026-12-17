// The agent's idea of "now": the system clock plus an offset learned from the server when it reports clock skew.
// Tests replace it with a fixed or hand-moved clock.
namespace Itcc.Shared;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>A clock corrected by the server's time (set after a clock_skew answer). Thread-safe.</summary>
public sealed class ServerAdjustedClock(IClock inner) : IClock
{
    private long _offsetMs;

    public TimeSpan Offset => TimeSpan.FromMilliseconds(Interlocked.Read(ref _offsetMs));

    public DateTimeOffset UtcNow => inner.UtcNow + Offset;

    /// <summary>Learn the offset from the server's unix time; returns the new offset.</summary>
    public TimeSpan SetServerTime(long serverUnixSeconds)
    {
        var offset = DateTimeOffset.FromUnixTimeSeconds(serverUnixSeconds) - inner.UtcNow;
        Interlocked.Exchange(ref _offsetMs, (long)offset.TotalMilliseconds);
        return offset;
    }
}

/// <summary>A clock for tests: stays where it is put.</summary>
public sealed class ManualClock(DateTimeOffset start) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = start;
    public void Advance(TimeSpan by) => UtcNow += by;
}
