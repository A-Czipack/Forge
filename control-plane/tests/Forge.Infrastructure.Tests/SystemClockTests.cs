namespace Forge.Infrastructure.Tests;

public sealed class SystemClockTests
{
    [Fact]
    public void UtcNow_is_utc_and_truncated_to_the_microsecond()
    {
        var before = DateTimeOffset.UtcNow.AddTicks(-10);

        var now = new SystemClock().UtcNow;

        Assert.Equal(TimeSpan.Zero, now.Offset);
        Assert.Equal(0, now.Ticks % 10);
        Assert.InRange(now, before, DateTimeOffset.UtcNow);
    }
}
