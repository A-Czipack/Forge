using Forge.Domain.Jobs;

namespace Forge.Infrastructure.Tests;

public sealed class SystemRandomTests
{
    [Fact]
    public void Draws_are_in_0_to_1_and_vary()
    {
        var random = new SystemRandom();

        var draws = Enumerable.Range(0, 1_000).Select(_ => random.NextDouble()).ToList();

        Assert.All(draws, draw => Assert.InRange(draw, 0, 1));
        Assert.True(draws.Distinct().Count() > 1);
    }

    [Fact]
    public void With_the_default_jitter_the_delays_after_attempt_1_are_between_4_and_6_seconds_and_not_all_equal()
    {
        var random = new SystemRandom();
        var policy = new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2);

        var delays = Enumerable.Range(0, 1_000).Select(_ => policy.DelayAfter(1, random.NextDouble())).ToList();

        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6)));
        Assert.True(delays.Distinct().Count() > 1);
    }
}
