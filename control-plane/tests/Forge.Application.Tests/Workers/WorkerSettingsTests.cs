using Forge.Application.Workers;

namespace Forge.Application.Tests.Workers;

public sealed class WorkerSettingsTests
{
    [Fact]
    public void The_defaults_are_a_30_second_lease_and_a_10_second_heartbeat()
    {
        var settings = new WorkerSettings();

        Assert.Equal(TimeSpan.FromSeconds(30), settings.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.HeartbeatInterval);
        settings.Validate();
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-30, 10)]
    [InlineData(30, 0)]
    [InlineData(30, -1)]
    [InlineData(30, 30)]
    [InlineData(30, 40)]
    public void Inconsistent_settings_are_refused(int leaseSeconds, int heartbeatSeconds)
    {
        var settings = new WorkerSettings
        {
            LeaseDuration = TimeSpan.FromSeconds(leaseSeconds),
            HeartbeatInterval = TimeSpan.FromSeconds(heartbeatSeconds),
        };

        Assert.Throws<InvalidOperationException>(settings.Validate);
    }
}
