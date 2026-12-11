using Forge.Application.Workers;

namespace Forge.Application.Tests.Workers;

public sealed class WorkerSettingsTests
{
    [Fact]
    public void The_defaults_are_a_30_second_lease_a_10_second_heartbeat_and_offline_after_30_seconds()
    {
        var settings = new WorkerSettings();

        Assert.Equal(TimeSpan.FromSeconds(30), settings.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), settings.OfflineAfter);
        Assert.Empty(settings.Problems());
        settings.Validate();
    }

    [Theory]
    [InlineData(0, 10, 30)]
    [InlineData(-30, 10, 30)]
    [InlineData(30, 0, 30)]
    [InlineData(30, -1, 30)]
    [InlineData(30, 30, 40)]
    [InlineData(30, 40, 50)]
    [InlineData(30, 10, 0)]
    [InlineData(30, 10, -30)]
    [InlineData(30, 10, 10)]
    [InlineData(30, 10, 5)]
    public void Inconsistent_settings_are_refused(int leaseSeconds, int heartbeatSeconds, int offlineSeconds)
    {
        var settings = new WorkerSettings
        {
            LeaseDuration = TimeSpan.FromSeconds(leaseSeconds),
            HeartbeatInterval = TimeSpan.FromSeconds(heartbeatSeconds),
            OfflineAfter = TimeSpan.FromSeconds(offlineSeconds),
        };

        Assert.NotEmpty(settings.Problems());
        Assert.Throws<InvalidOperationException>(settings.Validate);
    }

    [Fact]
    public void Every_problem_is_listed()
    {
        var settings = new WorkerSettings
        {
            LeaseDuration = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.FromSeconds(-1),
            OfflineAfter = TimeSpan.Zero,
        };

        var exception = Assert.Throws<InvalidOperationException>(settings.Validate);

        Assert.Equal(3, settings.Problems().Count);
        Assert.Contains("Workers:LeaseDuration", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Workers:HeartbeatInterval", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Workers:OfflineAfter", exception.Message, StringComparison.Ordinal);
    }
}
