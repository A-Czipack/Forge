using System.Diagnostics.CodeAnalysis;
using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// Queue of the jobs waiting for a worker (ADR-0006): leases queued jobs to workers, and tells the workers waiting
/// in a long poll when jobs of their types are queued. Implemented on PostgreSQL by Forge.Infrastructure
/// (<c>FOR UPDATE SKIP LOCKED</c>, <c>LISTEN forge_jobs</c>).
/// </summary>
[SuppressMessage("Naming", "CA1711", Justification = "Name of the port in ADR-0006 and the architecture: it is the job queue.")]
public interface IJobQueue
{
    /// <summary>
    /// Leases to the worker up to <paramref name="maxJobs"/> queued jobs of the given types, available now, by
    /// priority then oldest availability: each one gets a new lease and attempt (<see cref="Job.Lease"/>), all
    /// committed in one transaction. Jobs being leased by a concurrent call are skipped, so that a job is leased
    /// to a single worker. Returns the leased jobs, in that order; none when no job is available.
    /// </summary>
    Task<IReadOnlyList<Job>> LeaseAsync(
        string workerId,
        IReadOnlyCollection<JobType> jobTypes,
        int maxJobs,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends up to <paramref name="batchSize"/> running attempts whose lease is expired at <paramref name="now"/>, the
    /// longest expired first, through the domain (<see cref="Job.ExpireLease"/>, with <paramref name="retryPolicy"/> and a draw
    /// of <paramref name="random"/> per job), all committed in one transaction (F016).
    /// Jobs being changed by a concurrent call are skipped, so that a lease is expired once. Returns the expired leases,
    /// in that order; none when no lease is expired.
    /// </summary>
    Task<IReadOnlyList<ExpiredLease>> ExpireLeasesAsync(
        DateTimeOffset now,
        int batchSize,
        RetryPolicy retryPolicy,
        IRandom random,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts watching the jobs queued with one of <paramref name="jobTypes"/>. Start it before looking for
    /// jobs, so that none queued meanwhile goes unnoticed. Holds no database connection.
    /// </summary>
    Task<IJobQueueWatch> WatchAsync(IReadOnlyCollection<JobType> jobTypes, CancellationToken cancellationToken = default);
}

/// <summary>Watch of the jobs queued with some types (<see cref="IJobQueue.WatchAsync"/>); dispose it to stop.</summary>
public interface IJobQueueWatch : IDisposable
{
    /// <summary>
    /// Waits at most <paramref name="timeout"/> until a job of a watched type may have been queued since the
    /// previous wait (or since the start of the watch). Returns true when signalled, false on timeout. A signal
    /// can be lost (connection loss): look for jobs again from time to time anyway.
    /// </summary>
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
