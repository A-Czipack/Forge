namespace Forge.Application.Workers;

/// <summary>Lease and heartbeat timing given to the workers at registration, from the configuration section <c>Workers</c>.</summary>
public sealed class WorkerSettings
{
    /// <summary>Default <see cref="LeaseDuration"/>: 30 seconds.</summary>
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>Default <see cref="HeartbeatInterval"/>: 10 seconds.</summary>
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>Duration of a lease, extended by each heartbeat (<c>Workers:LeaseDuration</c>).</summary>
    public TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    /// <summary>Interval at which a worker must send its heartbeat (<c>Workers:HeartbeatInterval</c>); shorter than a lease.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = DefaultHeartbeatInterval;

    /// <summary>Throws when the settings are inconsistent: durations not positive, or a heartbeat not shorter than a lease.</summary>
    public void Validate()
    {
        if (LeaseDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Workers:LeaseDuration must be positive.");
        }

        if (HeartbeatInterval <= TimeSpan.Zero || HeartbeatInterval >= LeaseDuration)
        {
            throw new InvalidOperationException("Workers:HeartbeatInterval must be positive and shorter than Workers:LeaseDuration.");
        }
    }
}
