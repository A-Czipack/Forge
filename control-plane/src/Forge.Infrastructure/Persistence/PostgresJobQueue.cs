using Forge.Application;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Infrastructure.Persistence;

/// <summary>
/// Job queue on PostgreSQL (F010, docs/architecture/data-model.md §3): the queued jobs are locked by explicit SQL
/// (<c>FOR UPDATE SKIP LOCKED</c>, served by the partial index <c>ix_jobs_queued</c>), then leased through the
/// domain (<see cref="Job.Lease"/>) and saved, in the same transaction. Notifications come from the
/// <see cref="JobNotificationListener"/> of the instance.
/// </summary>
internal sealed class PostgresJobQueue(ForgeDbContext db, IClock clock, JobNotificationListener listener) : IJobQueue
{
    public async Task<IReadOnlyList<Job>> LeaseAsync(
        string workerId,
        IReadOnlyCollection<JobType> jobTypes,
        int maxJobs,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(jobTypes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxJobs, 1);

        string[] types = [.. jobTypes.Select(type => type.Value).Distinct(StringComparer.Ordinal)];
        if (types.Length == 0)
        {
            return [];
        }

        // At PostgreSQL's precision, so that the leases returned are exactly those stored.
        var now = TruncateToMicroseconds(clock.UtcNow);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Rows locked by a concurrent lease are skipped: each job goes to one worker only. The locks are held until the commit.
        var ids = await db.Database.SqlQuery<Guid>(
            $"""
            SELECT id AS "Value"
            FROM jobs
            WHERE status = 'Queued'
              AND job_type = ANY({types})
              AND available_at <= {now}
            ORDER BY priority DESC, available_at, id
            LIMIT {maxJobs}
            FOR UPDATE SKIP LOCKED
            """)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return [];
        }

        JobId[] lockedIds = [.. ids.Select(id => new JobId(id))];
        var loaded = await db.Jobs
            .Where(job => lockedIds.Contains(job.Id))
            .ToDictionaryAsync(job => job.Id.Value, cancellationToken);

        var jobs = ids.Select(id => loaded[id]).ToList();
        foreach (var job in jobs)
        {
            var result = job.Lease(workerId, now, leaseDuration);
            if (!result.IsSuccess)
            {
                // Locked while Queued, the job cannot have changed: a failure here is a bug.
                throw new InvalidOperationException($"Job {job.Id} could not be leased: {result.Error!.Message}");
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return jobs;
    }

    public async Task<IReadOnlyList<ExpiredLease>> ExpireLeasesAsync(
        DateTimeOffset now,
        int batchSize,
        RetryPolicy retryPolicy,
        IRandom random,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentNullException.ThrowIfNull(retryPolicy);
        ArgumentNullException.ThrowIfNull(random);

        // At PostgreSQL's precision, as the stored times; the same instant for the selection and the domain.
        now = TruncateToMicroseconds(now);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Rows locked by a concurrent reaper or by a concurrent change of the job are skipped: a lease is expired once,
        // and a concurrent heartbeat or outcome blocked by these locks conflicts on row_version, then reads the new state.
        // Served by the partial index ix_jobs_running_lease_expires_at.
        var ids = await db.Database.SqlQuery<Guid>(
            $"""
            SELECT id AS "Value"
            FROM jobs
            WHERE status = 'Running'
              AND lease_expires_at <= {now}
            ORDER BY lease_expires_at, id
            LIMIT {batchSize}
            FOR UPDATE SKIP LOCKED
            """)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return [];
        }

        JobId[] lockedIds = [.. ids.Select(id => new JobId(id))];
        var loaded = await db.Jobs
            .Where(job => lockedIds.Contains(job.Id))
            .ToDictionaryAsync(job => job.Id.Value, cancellationToken);

        var expired = new List<ExpiredLease>(ids.Count);
        foreach (var job in ids.Select(id => loaded[id]))
        {
            var lease = job.CurrentLease!;
            var attempt = job.AttemptCount;
            var result = job.ExpireLease(now, retryPolicy, random.NextDouble());
            if (!result.IsSuccess)
            {
                // Locked while Running with an expired lease, the job cannot have changed: a failure here is a bug.
                throw new InvalidOperationException($"The lease of job {job.Id} could not be expired: {result.Error!.Message}");
            }

            expired.Add(new ExpiredLease(job.Id, lease.Id, lease.WorkerId, attempt, job.Status, job.Attempts[^1].Outcome));
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // A pass may chain many batches on the same context: keep only the current one tracked.
        db.ChangeTracker.Clear();
        return expired;
    }

    public Task<IJobQueueWatch> WatchAsync(IReadOnlyCollection<JobType> jobTypes, CancellationToken cancellationToken = default) =>
        listener.WatchAsync(jobTypes, cancellationToken);

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));
}
