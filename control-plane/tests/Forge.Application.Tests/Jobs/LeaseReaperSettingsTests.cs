using Forge.Application.Jobs;

namespace Forge.Application.Tests.Jobs;

public sealed class LeaseReaperSettingsTests
{
    [Fact]
    public void The_defaults_are_a_pass_every_5_seconds_by_batches_of_100_jobs()
    {
        var settings = new LeaseReaperSettings();

        Assert.Equal(TimeSpan.FromSeconds(5), settings.Interval);
        Assert.Equal(100, settings.BatchSize);
        Assert.Empty(settings.Problems());
    }

    [Theory]
    [InlineData(0, 100, "LeaseReaper:Interval")]
    [InlineData(-5, 100, "LeaseReaper:Interval")]
    [InlineData(5, 0, "LeaseReaper:BatchSize")]
    [InlineData(5, -1, "LeaseReaper:BatchSize")]
    public void Inconsistent_settings_are_refused(int intervalSeconds, int batchSize, string key)
    {
        var settings = new LeaseReaperSettings { Interval = TimeSpan.FromSeconds(intervalSeconds), BatchSize = batchSize };

        Assert.Contains(key, Assert.Single(settings.Problems()), StringComparison.Ordinal);
    }
}
