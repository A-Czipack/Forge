using System.Runtime.CompilerServices;
using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// A lease expired by the reaper: the attempt it covered ended <see cref="AttemptOutcome.Timeout"/> if it reached its
/// deadline (F020), <see cref="AttemptOutcome.LeaseExpired"/> otherwise.
/// </summary>
/// <param name="JobId">The job of the attempt.</param>
/// <param name="LeaseId">The expired lease.</param>
/// <param name="WorkerId">The worker that held the lease.</param>
/// <param name="Attempt">Number of the attempt.</param>
/// <param name="Status">Status of the job afterwards: Queued, Failed or Cancelled.</param>
/// <param name="Outcome">Outcome of the attempt: <see cref="AttemptOutcome.LeaseExpired"/> or <see cref="AttemptOutcome.Timeout"/>.</param>
public sealed record ExpiredLease(JobId JobId, LeaseId LeaseId, string WorkerId, int Attempt, JobStatus Status, AttemptOutcome Outcome);

/// <summary>
/// Use case: one pass of the lease reaper (F016). Ends the running attempts whose lease is expired at the time of the pass
/// (<see cref="AttemptOutcome.Timeout"/> when the lease, capped at the deadline of the attempt, reached it: F020),
/// the longest expired first, in batches of <see cref="LeaseReaperSettings.BatchSize"/> jobs, one transaction each, as long
/// as a batch is full. Each job becomes Cancelled if a cancellation was requested, otherwise Queued while attempts remain,
/// available after the delay of the <see cref="RetryPolicy"/> from the time of the pass (F017), otherwise Failed. Safe to run on several instances at once: a lease is expired once.
/// </summary>
public sealed class ReapExpiredLeases(IJobQueue queue, IClock clock, LeaseReaperSettings settings, RetryPolicy retryPolicy, IRandom random)
{
    /// <summary>
    /// Runs the pass; yields each expired lease once its batch is committed, so that the expirations of the batches already
    /// done are known even when a later batch fails.
    /// </summary>
    public async IAsyncEnumerable<ExpiredLease> ExecuteAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // One time for the whole pass: leases expiring meanwhile wait for the next pass, and the pass ends.
        var now = clock.UtcNow;
        while (true)
        {
            var expired = await queue.ExpireLeasesAsync(now, settings.BatchSize, retryPolicy, random, cancellationToken);
            foreach (var lease in expired)
            {
                yield return lease;
            }

            if (expired.Count < settings.BatchSize)
            {
                yield break;
            }
        }
    }
}
