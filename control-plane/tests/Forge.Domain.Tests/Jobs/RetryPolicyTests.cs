using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Delay between two attempts (F017): <c>min(base × 2^(n−1), max) × (1 + u)</c>, u in [−jitter, +jitter].</summary>
public sealed class RetryPolicyTests
{
    private static readonly RetryPolicy _default = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2);
    private static readonly RetryPolicy _withoutJitter = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0);

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 80)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]
    [InlineData(8, 300)]
    [InlineData(64, 300)]
    [InlineData(65, 300)]
    [InlineData(1_000, 300)]
    [InlineData(int.MaxValue, 300)]
    public void The_delay_doubles_after_each_attempt_up_to_the_cap(int attempt, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), _withoutJitter.DelayAfter(attempt, 0.37));
        Assert.Equal(TimeSpan.FromSeconds(seconds), _default.DelayAfter(attempt, 0.5));
    }

    [Theory]
    [InlineData(1, 0, 4_000)]
    [InlineData(1, 0.25, 4_500)]
    [InlineData(1, 1, 6_000)]
    [InlineData(10, 0, 240_000)]
    [InlineData(10, 1, 360_000)]
    public void The_jitter_moves_the_delay_after_the_cap(int attempt, double draw, int milliseconds) =>
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), _default.DelayAfter(attempt, draw));

    [Fact]
    public void The_delay_is_in_whole_milliseconds()
    {
        var delay = _default.DelayAfter(1, 0.123456789);

        Assert.Equal(0, delay.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.Equal(TimeSpan.FromMilliseconds(4_247), delay);
    }

    [Fact]
    public void The_delay_never_overflows()
    {
        var unbounded = new RetryPolicy(TimeSpan.FromMilliseconds(1), TimeSpan.MaxValue, 0.5);

        Assert.Equal(TimeSpan.MaxValue, unbounded.DelayAfter(int.MaxValue, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(1L << 40), unbounded.DelayAfter(41, 0.5));
    }

    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(-1, 0.5)]
    [InlineData(1, -0.01)]
    [InlineData(1, 1.01)]
    [InlineData(1, double.NaN)]
    public void An_attempt_below_1_or_a_draw_out_of_0_to_1_is_refused(int attempt, double draw) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _default.DelayAfter(attempt, draw));

    [Theory]
    [InlineData(0, 300, 0.2)]
    [InlineData(-5, 300, 0.2)]
    [InlineData(5, 4, 0.2)]
    [InlineData(5, 300, 1)]
    [InlineData(5, 300, -0.1)]
    [InlineData(5, 300, double.NaN)]
    public void An_inconsistent_policy_is_refused(int baseSeconds, int maxSeconds, double jitter) =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RetryPolicy(TimeSpan.FromSeconds(baseSeconds), TimeSpan.FromSeconds(maxSeconds), jitter));

    [Fact]
    public void The_cap_may_equal_the_base()
    {
        var constant = new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 0);

        Assert.Equal(TimeSpan.FromSeconds(5), constant.DelayAfter(3, 0));
    }
}
