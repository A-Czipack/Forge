using Forge.Application.Jobs;
using Forge.Application.Workers;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests;

/// <summary>Timing of the workers and of the lease reaper read at startup (F016).</summary>
public sealed class TimingSettingsStartupTests
{
    [Fact]
    public void The_configured_values_are_used()
    {
        using var factory = new ForgeApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder
            .UseSetting("LeaseReaper:Interval", "00:00:02")
            .UseSetting("LeaseReaper:BatchSize", "25")
            .UseSetting("Workers:OfflineAfter", "00:01:00"));

        var leaseReaper = configured.Services.GetRequiredService<LeaseReaperSettings>();
        var workers = configured.Services.GetRequiredService<WorkerSettings>();

        Assert.Equal(TimeSpan.FromSeconds(2), leaseReaper.Interval);
        Assert.Equal(25, leaseReaper.BatchSize);
        Assert.Equal(TimeSpan.FromMinutes(1), workers.OfflineAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), workers.LeaseDuration);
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
            .UseSetting("Workers:OfflineAfter", "00:00:10"));

        var exception = Assert.Throws<InvalidOperationException>(() => configured.Services);

        Assert.Equal(
            "The timing settings are invalid: LeaseReaper:Interval must be a duration (hh:mm:ss), not 'soon'. "
            + "Workers:OfflineAfter must be longer than Workers:HeartbeatInterval. LeaseReaper:BatchSize must be at least 1.",
            exception.Message);
    }
}
