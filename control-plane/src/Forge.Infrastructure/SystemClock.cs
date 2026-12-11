using Forge.Application;

namespace Forge.Infrastructure;

/// <summary>
/// The machine clock, in UTC, truncated to the microsecond: the precision of PostgreSQL timestamps,
/// so that a time returned before saving (e.g. the creation time of a submitted job) equals the stored one.
/// </summary>
public sealed class SystemClock : IClock
{
    private const long TicksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;

    public DateTimeOffset UtcNow
    {
        get
        {
            var now = TimeProvider.System.GetUtcNow();
            return now.AddTicks(-(now.Ticks % TicksPerMicrosecond));
        }
    }
}
