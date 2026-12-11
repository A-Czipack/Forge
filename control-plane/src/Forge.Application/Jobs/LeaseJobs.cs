using System.Diagnostics;
using Forge.Application.Workers;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>A lease request of a worker, as received from it, not validated yet: <see cref="LeaseJobs"/> checks it.</summary>
/// <param name="WorkerId">Id of the registered worker.</param>
/// <param name="MaxJobs">Number of jobs the worker can take now (its free slots).</param>
/// <param name="WaitTimeout">How long to wait for jobs when none is available; none or zero: do not wait.</param>
public sealed record LeaseJobsCommand(string? WorkerId, long MaxJobs, TimeSpan? WaitTimeout);

/// <summary>Outcome of <see cref="LeaseJobs"/>.</summary>
public abstract record LeaseJobsResult;

/// <summary>Jobs leased to the worker, each <see cref="JobStatus.Running"/> under a new lease; none when the wait elapsed.</summary>
public sealed record JobsLeased(IReadOnlyList<Job> Jobs) : LeaseJobsResult;

/// <summary>No worker is registered with this id, or it deregistered (Offline): it must register again.</summary>
public sealed record LeaseWorkerNotFound(string WorkerId) : LeaseJobsResult;

/// <summary>The request is invalid: messages by field name (as in the worker protocol).</summary>
public sealed record LeaseJobsInvalid(IReadOnlyDictionary<string, string[]> Errors) : LeaseJobsResult;

/// <summary>
/// Use case: a worker asks for jobs (F010). Leases it at most as many queued jobs of its declared types as it asks,
/// and as its maximum concurrency allows. When none is available, waits for one (long poll) until the wait timeout,
/// capped at <see cref="MaxWaitTimeout"/>: woken when a job of its types is queued, and looking again every
/// <see cref="RescanInterval"/> in case a notification was lost. Cancelling the call ends the wait at once.
/// A <see cref="WorkerStatus.Draining"/> worker is leased nothing (F022): it is answered at once without job, and a wait
/// ends without job at the latest at the next look once the worker drains, whichever instance recorded the drain.
/// </summary>
public sealed class LeaseJobs(IForgeDbContext db, IJobQueue queue, WorkerSettings settings)
{
    /// <summary>Longest wait of a lease request, whatever the worker asks.</summary>
    public static readonly TimeSpan MaxWaitTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Interval at which a waiting request looks for jobs again even without notification.</summary>
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(1);

    /// <summary>Field names of the errors, as in the worker protocol (<c>LeaseJobsRequest</c>).</summary>
    public static class Fields
    {
        public const string WorkerId = "worker_id";
        public const string MaxJobs = "max_jobs";
        public const string WaitTimeout = "wait_timeout";
    }

    /// <summary>Wait actually applied for a requested one: none or zero means no wait, longer than <see cref="MaxWaitTimeout"/> is capped.</summary>
    public static TimeSpan EffectiveWaitTimeout(TimeSpan? requested) =>
        requested is { } wait && wait > TimeSpan.Zero
            ? wait < MaxWaitTimeout ? wait : MaxWaitTimeout
            : TimeSpan.Zero;

    public async Task<LeaseJobsResult> ExecuteAsync(LeaseJobsCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = Validate(command);
        if (errors.Count > 0)
        {
            return new LeaseJobsInvalid(errors.ToDictionary());
        }

        var workerId = command.WorkerId!;
        var worker = await db.Workers.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workerId, cancellationToken);
        if (worker is null || worker.Status == WorkerStatus.Offline)
        {
            return new LeaseWorkerNotFound(workerId);
        }

        if (worker.Status == WorkerStatus.Draining)
        {
            return new JobsLeased([]);
        }

        // The worker cannot run more jobs at once than its declared concurrency: ask for no more.
        var maxJobs = (int)Math.Min(command.MaxJobs, worker.MaxConcurrency);
        var wait = EffectiveWaitTimeout(command.WaitTimeout);
        if (wait == TimeSpan.Zero)
        {
            return new JobsLeased(await LeaseAsync(worker, maxJobs, cancellationToken));
        }

        // Watch before looking: a job queued between the look and the wait wakes the wait at once.
        using var watch = await queue.WatchAsync(worker.JobTypes, cancellationToken);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var jobs = await LeaseAsync(worker, maxJobs, cancellationToken);
            var remaining = wait - Stopwatch.GetElapsedTime(start);
            if (jobs.Count > 0 || remaining <= TimeSpan.Zero)
            {
                return new JobsLeased(jobs);
            }

            await watch.WaitAsync(remaining < RescanInterval ? remaining : RescanInterval, cancellationToken);

            // The worker may have drained or deregistered meanwhile, through any instance: look again before leasing.
            switch (await StatusAsync(workerId, cancellationToken))
            {
                case null or WorkerStatus.Offline:
                    return new LeaseWorkerNotFound(workerId);
                case WorkerStatus.Draining:
                    return new JobsLeased([]);
            }
        }
    }

    private Task<WorkerStatus?> StatusAsync(string workerId, CancellationToken cancellationToken) =>
        db.Workers.AsNoTracking()
            .Where(w => w.Id == workerId)
            .Select(w => (WorkerStatus?)w.Status)
            .SingleOrDefaultAsync(cancellationToken);

    private Task<IReadOnlyList<Job>> LeaseAsync(Worker worker, int maxJobs, CancellationToken cancellationToken) =>
        queue.LeaseAsync(worker.Id, worker.JobTypes, maxJobs, settings.LeaseDuration, cancellationToken);

    private static ValidationErrors Validate(LeaseJobsCommand command)
    {
        var errors = new ValidationErrors();
        if (!Worker.IsValidId(command.WorkerId))
        {
            errors.Add(Fields.WorkerId, $"The worker id must have 1 to {Worker.MaxIdLength} printable ASCII characters, not only spaces.");
        }

        if (command.MaxJobs < 1)
        {
            errors.Add(Fields.MaxJobs, "At least one job must be asked for.");
        }

        if (command.WaitTimeout < TimeSpan.Zero)
        {
            errors.Add(Fields.WaitTimeout, "The wait timeout cannot be negative.");
        }

        return errors;
    }
}
