using Forge.Application.Jobs;
using Forge.Domain.Jobs;

namespace Forge.Application.Tests.Jobs;

public sealed class RetrySettingsTests
{
    [Fact]
    public void The_defaults_are_5_seconds_doubled_up_to_5_minutes_with_20_percent_of_jitter()
    {
        var settings = new RetrySettings();

        Assert.Equal(TimeSpan.FromSeconds(5), settings.BaseDelay);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.MaxDelay);
        Assert.Equal(0.2, settings.Jitter);
        Assert.Empty(settings.Problems());
        Assert.Equal(new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2), settings.ToPolicy());
    }

    [Theory]
    [InlineData(0, 300, 0.2, "Retry:BaseDelay must be positive.")]
    [InlineData(-5, 300, 0.2, "Retry:BaseDelay must be positive.")]
    [InlineData(5, 0, 0.2, "Retry:MaxDelay must be positive.")]
    [InlineData(5, 4, 0.2, "Retry:MaxDelay must not be shorter than Retry:BaseDelay.")]
    [InlineData(5, 300, 1, "Retry:Jitter must be at least 0 and less than 1.")]
    [InlineData(5, 300, -0.1, "Retry:Jitter must be at least 0 and less than 1.")]
    [InlineData(5, 300, double.NaN, "Retry:Jitter must be at least 0 and less than 1.")]
    public void Inconsistent_settings_are_refused(int baseSeconds, int maxSeconds, double jitter, string problem)
    {
        var settings = new RetrySettings
        {
            BaseDelay = TimeSpan.FromSeconds(baseSeconds),
            MaxDelay = TimeSpan.FromSeconds(maxSeconds),
            Jitter = jitter,
        };

        Assert.Equal(problem, Assert.Single(settings.Problems()));
    }

    [Fact]
    public void Every_problem_is_listed()
    {
        var settings = new RetrySettings { BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero, Jitter = 2 };

        Assert.Equal(3, settings.Problems().Count);
    }

    [Fact]
    public void A_constant_delay_without_jitter_is_consistent() =>
        Assert.Empty(new RetrySettings { BaseDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromSeconds(5), Jitter = 0 }.Problems());
}
