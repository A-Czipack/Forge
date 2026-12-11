using Forge.Application.Jobs;
using Forge.Application.Workers;
using Forge.Domain.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests;

/// <summary>Timing of the workers and of the lease reaper (F016), and of the retries (F017), read at startup.</summary>
public sealed class TimingSettingsStartupTests
{
    [Fact]
    public void The_configured_values_are_used()
    {
        using var factory = new ForgeApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder
            .UseSetting("LeaseReaper:Interval", "00:00:02")
            .UseSetting("LeaseReaper:BatchSize", "25")
            .UseSetting("Workers:OfflineAfter", "00:01:00")
            .UseSetting("Retry:BaseDelay", "00:00:02")
            .UseSetting("Retry:MaxDelay", "00:10:00")
            .UseSetting("Retry:Jitter", "0.5"));

        var leaseReaper = configured.Services.GetRequiredService<LeaseReaperSettings>();
        var workers = configured.Services.GetRequiredService<WorkerSettings>();
        var retry = configured.Services.GetRequiredService<RetryPolicy>();

        Assert.Equal(TimeSpan.FromSeconds(2), leaseReaper.Interval);
        Assert.Equal(25, leaseReaper.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(1), workers.OfflineAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), workers.LeaseDuration);
        Assert.Equal(new RetryPolicy(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(10), 0.5), retry);
    }

    [Fact]
    public void The_retry_policy_has_its_defaults_when_not_configured()
    {
        using var factory = new ForgeApiFactory();

        Assert.Equal(new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2), factory.Services.GetRequiredService<RetryPolicy>());
    }

    [Theory]
    [InlineData("LeaseReaper:Interval", "00:00:00", "LeaseReaper:Interval must be positive.")]
    [InlineData("LeaseReaper:Interval", "-00:00:05", "LeaseReaper:Interval must be positive.")]
    [InlineData("LeaseReaper:Interval", "five seconds", "LeaseReaper:Interval must be a duration (hh:mm:ss), not 'five seconds'.")]
    [InlineData("LeaseReaper:BatchSize", "0", "LeaseReaper:BatchSize must be at least 1.")]
    [InlineData("LeaseReaper:BatchSize", "many", "LeaseReaper:BatchSize must be an integer, not 'many'.")]
    [InlineData("Workers:OfflineAfter", "00:00:00", "Workers:OfflineAfter must be positive.")]
    [InlineData("Workers:OfflineAfter", "00:00:10", "Workers:OfflineAfter must be longer than Workers:HeartbeatInterval.")]
    [InlineData("Workers:LeaseDuration", "00:00:05", "Workers:HeartbeatInterval must be shorter than Workers:LeaseDuration.")]
    [InlineData("Retry:BaseDelay", "00:00:00", "Retry:BaseDelay must be positive.")]
    [InlineData("Retry:BaseDelay", "00:06:00", "Retry:MaxDelay must not be shorter than Retry:BaseDelay.")]
    [InlineData("Retry:MaxDelay", "-00:05:00", "Retry:MaxDelay must be positive.")]
    [InlineData("Retry:MaxDelay", "later", "Retry:MaxDelay must be a duration (hh:mm:ss), not 'later'.")]
    [InlineData("Retry:Jitter", "1", "Retry:Jitter must be at least 0 and less than 1.")]
    [InlineData("Retry:Jitter", "-0.2", "Retry:Jitter must be at least 0 and less than 1.")]
    [InlineData("Retry:Jitter", "20%", "Retry:Jitter must be a number, not '20%'.")]
    [InlineData("Retry:Jitter", "NaN", "Retry:Jitter must be a number, not 'NaN'.")]
    public void An_invalid_value_prevents_the_startup(string key, string value, string problem)
    {
        using var factory = new ForgeApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        var exception = Assert.Throws<InvalidOperationException>(() => configured.Services);

        Assert.Equal($"The timing settings are invalid: {problem}", exception.Message);
    }

    [Fact]
    public void Every_invalid_value_is_listed()
    {
        using var factory = new ForgeApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder
            .UseSetting("LeaseReaper:Interval", "soon")
            .UseSetting("LeaseReaper:BatchSize", "0")
            .UseSetting("Workers:OfflineAfter", "00:00:10")
            .UseSetting("Retry:BaseDelay", "00:10:00")
            .UseSetting("Retry:Jitter", "1.5"));

        var exception = Assert.Throws<InvalidOperationException>(() => configured.Services);

        Assert.Equal(
            "The timing settings are invalid: LeaseReaper:Interval must be a duration (hh:mm:ss), not 'soon'. "
            + "Workers:OfflineAfter must be longer than Workers:HeartbeatInterval. LeaseReaper:BatchSize must be at least 1. "
            + "Retry:MaxDelay must not be shorter than Retry:BaseDelay. Retry:Jitter must be at least 0 and less than 1.",
            exception.Message);
    }
}
