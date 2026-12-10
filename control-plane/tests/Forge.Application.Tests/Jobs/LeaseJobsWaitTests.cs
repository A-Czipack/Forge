using Forge.Application.Jobs;

namespace Forge.Application.Tests.Jobs;

public sealed class LeaseJobsWaitTests
{
    [Fact]
    public void No_wait_timeout_means_no_wait() => Assert.Equal(TimeSpan.Zero, LeaseJobs.EffectiveWaitTimeout(null));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1_500, 1_500)]
    [InlineData(20_000, 20_000)]
    [InlineData(20_001, 20_000)]
    [InlineData(3_600_000, 20_000)]
    public void The_wait_is_the_requested_one_capped_at_20_seconds(int requestedMs, int expectedMs) =>
        Assert.Equal(
            TimeSpan.FromMilliseconds(expectedMs),
            LeaseJobs.EffectiveWaitTimeout(TimeSpan.FromMilliseconds(requestedMs)));
}
