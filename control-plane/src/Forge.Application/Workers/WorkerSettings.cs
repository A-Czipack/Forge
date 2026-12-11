namespace Forge.Application.Workers;

/// <summary>
/// Lease and heartbeat timing given to the workers at registration, and the silence after which a worker is considered
/// offline, from the configuration section <c>Workers</c>.
/// </summary>
public sealed class WorkerSettings
{
    /// <summary>Default <see cref="LeaseDuration"/>: 30 seconds.</summary>
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>Default <see cref="HeartbeatInterval"/>: 10 seconds.</summary>
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>Default <see cref="OfflineAfter"/>: 30 seconds, that is 3 heartbeats.</summary>
    public static readonly TimeSpan DefaultOfflineAfter = TimeSpan.FromSeconds(30);

    /// <summary>Duration of a lease, extended by each heartbeat (<c>Workers:LeaseDuration</c>).</summary>
    public TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    /// <summary>Interval at which a worker must send its heartbeat (<c>Workers:HeartbeatInterval</c>); shorter than a lease.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = DefaultHeartbeatInterval;

    /// <summary>
    /// Silence after which a worker is marked offline by the liveness tracker (<c>Workers:OfflineAfter</c>, F016);
    /// longer than <see cref="HeartbeatInterval"/>.
    /// </summary>
    public TimeSpan OfflineAfter { get; init; } = DefaultOfflineAfter;

    /// <summary>Every inconsistency of the settings: durations not positive, a heartbeat not shorter than a lease nor than the offline silence.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (LeaseDuration <= TimeSpan.Zero)
        {
            problems.Add("Workers:LeaseDuration must be positive.");
        }

        if (HeartbeatInterval <= TimeSpan.Zero)
        {
            problems.Add("Workers:HeartbeatInterval must be positive.");
        }
        else if (HeartbeatInterval >= LeaseDuration)
        {
            problems.Add("Workers:HeartbeatInterval must be shorter than Workers:LeaseDuration.");
        }

        if (OfflineAfter <= TimeSpan.Zero)
        {
            problems.Add("Workers:OfflineAfter must be positive.");
        }
        else if (OfflineAfter <= HeartbeatInterval)
        {
            problems.Add("Workers:OfflineAfter must be longer than Workers:HeartbeatInterval.");
        }

        return problems;
    }

    /// <summary>Throws, listing every problem, when the settings are inconsistent (see <see cref="Problems"/>).</summary>
    public void Validate()
    {
        var problems = Problems();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The worker settings are invalid: {string.Join(" ", problems)}");
        }
    }
}
