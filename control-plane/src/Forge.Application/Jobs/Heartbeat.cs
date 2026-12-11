using Forge.Application.Workers;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>A heartbeat of a worker, as received from it, not validated yet: <see cref="Heartbeat"/> checks it.</summary>
/// <param name="WorkerId">Id of the registered worker.</param>
/// <param name="LeaseIds">Leases the worker holds, in their text form.</param>
public sealed record HeartbeatCommand(string? WorkerId, IReadOnlyList<string?>? LeaseIds);

/// <summary>Outcome of <see cref="Heartbeat"/>.</summary>
public abstract record HeartbeatResult;

/// <summary>
/// The heartbeat is recorded. The leases still held by the worker are extended until <paramref name="ExtendedUntil"/>
/// (none when no lease was extended); the worker must abandon the <paramref name="Lost"/> ones and stop the attempts of the
/// <paramref name="CancelRequested"/> ones.
/// </summary>
/// <param name="ExtendedUntil">New expiry of the extended leases; null when none was extended.</param>
/// <param name="Lost">Lease ids, as sent, that are malformed, unknown, expired, finished or held by another worker.</param>
/// <param name="CancelRequested">
/// Lease ids, as sent and in their order, extended by this heartbeat whose job a client asked to cancel (F019).
/// </param>
public sealed record HeartbeatRecorded(DateTimeOffset? ExtendedUntil, IReadOnlyList<string> Lost, IReadOnlyList<string> CancelRequested)
    : HeartbeatResult;

/// <summary>No worker is registered with this id, or it deregistered (Offline): it must register again.</summary>
public sealed record HeartbeatWorkerNotFound(string WorkerId) : HeartbeatResult;

/// <summary>The heartbeat is invalid: messages by field name (as in the worker protocol).</summary>
public sealed record HeartbeatInvalid(IReadOnlyDictionary<string, string[]> Errors) : HeartbeatResult;

/// <summary>
/// Use case: a worker sends its heartbeat (F011), one for all its leases. Each lease it still holds (current and unexpired
/// lease of a running job, granted to this worker) is extended to now + the lease duration; the others are reported
/// lost. An extended lease whose job a client asked to cancel is listed in <see cref="HeartbeatRecorded.CancelRequested"/>
/// at each heartbeat until the attempt ends (F019): the lease keeps being extended, so that the worker stops cleanly. The
/// heartbeat is also the worker's latest sign of life (<see cref="Worker.LastHeartbeatAt"/>).
/// </summary>
public sealed class Heartbeat(IForgeDbContext db, IClock clock, WorkerSettings settings)
{
    /// <summary>Field names of the errors, as in the worker protocol (<c>HeartbeatRequest</c>).</summary>
    public static class Fields
    {
        public const string WorkerId = "worker_id";
    }

    public async Task<HeartbeatResult> ExecuteAsync(HeartbeatCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!Worker.IsValidId(command.WorkerId))
        {
            var errors = new ValidationErrors();
            errors.Add(Fields.WorkerId, $"The worker id must have 1 to {Worker.MaxIdLength} printable ASCII characters, not only spaces.");
            return new HeartbeatInvalid(errors.ToDictionary());
        }

        // Duplicates merged, in the order of the request.
        string[] leaseIds = [.. (command.LeaseIds ?? []).Select(id => id ?? string.Empty).Distinct(StringComparer.Ordinal)];
        var workerId = command.WorkerId;
        return await OptimisticConcurrency.RetryAsync(db, token => RecordAsync(workerId, leaseIds, token), cancellationToken);
    }

    private async Task<HeartbeatResult> RecordAsync(string workerId, string[] leaseIds, CancellationToken cancellationToken)
    {
        var worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == workerId, cancellationToken);
        if (worker is null || worker.Status == WorkerStatus.Offline)
        {
            return new HeartbeatWorkerNotFound(workerId);
        }

        var leases = leaseIds
            .Select(text => (Text: text, Id: LeaseId.TryParse(text, out var id) ? id : (LeaseId?)null))
            .ToList();
        LeaseId[] wanted = [.. leases.Where(lease => lease.Id is not null).Select(lease => lease.Id!.Value).Distinct()];
        var jobs = wanted.Length == 0
            ? []
            : await db.Jobs
                .Where(job => job.Status == JobStatus.Running && job.Attempts.Any(attempt => wanted.Contains(attempt.LeaseId)))
                .ToListAsync(cancellationToken);

        var now = clock.UtcNow;
        var extended = false;
        var lost = new List<string>();
        var cancelRequested = new List<string>();
        foreach (var (text, id) in leases)
        {
            if (id is { } leaseId
                && jobs.Find(job => job.CurrentLease?.Id == leaseId) is { } job
                && job.CurrentLease!.WorkerId == workerId
                && job.ExtendLease(leaseId, now, settings.LeaseDuration).IsSuccess)
            {
                extended = true;
                if (job.CancelRequested)
                {
                    cancelRequested.Add(text);
                }
            }
            else
            {
                lost.Add(text);
            }
        }

        worker.RecordHeartbeat(now);
        await db.SaveChangesAsync(cancellationToken);
        return new HeartbeatRecorded(extended ? now + settings.LeaseDuration : null, lost, cancelRequested);
    }
}
