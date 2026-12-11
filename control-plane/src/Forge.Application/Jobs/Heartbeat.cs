using Forge.Application.Workers;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>A heartbeat of a worker, as received from it, not validated yet: <see cref="Heartbeat"/> checks it.</summary>
/// <param name="WorkerId">Id of the registered worker.</param>
/// <param name="Leases">Leases the worker holds, each with the progress of its attempt if it reports one.</param>
public sealed record HeartbeatCommand(string? WorkerId, IReadOnlyList<HeartbeatLease>? Leases);

/// <summary>A lease held by a worker, as sent in its heartbeat (<c>LeaseProgress</c>).</summary>
/// <param name="LeaseId">The lease, in its text form.</param>
/// <param name="Progress">Fraction done of its attempt, reported by the worker; null when absent. Normalized by the domain.</param>
/// <param name="Message">Progress message of its attempt; null when absent. Truncated by the domain.</param>
public sealed record HeartbeatLease(string? LeaseId, float? Progress = null, string? Message = null);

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
/// lost. The progress a worker reports with a lease it still holds is recorded on the job (F021), in the same update; the
/// progress of a lost lease is ignored. An extended lease whose job a client asked to cancel is listed in <see cref="HeartbeatRecorded.CancelRequested"/>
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

        // Duplicates merged, in the order of the request: the first entry of a lease is kept, with its progress.
        HeartbeatLease[] reported = [.. (command.Leases ?? [])
            .Select(lease => lease with { LeaseId = lease.LeaseId ?? string.Empty })
            .DistinctBy(lease => lease.LeaseId, StringComparer.Ordinal)];
        var workerId = command.WorkerId;
        return await OptimisticConcurrency.RetryAsync(db, token => RecordAsync(workerId, reported, token), cancellationToken);
    }

    private async Task<HeartbeatResult> RecordAsync(string workerId, HeartbeatLease[] reported, CancellationToken cancellationToken)
    {
        var worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == workerId, cancellationToken);
        if (worker is null || worker.Status == WorkerStatus.Offline)
        {
            return new HeartbeatWorkerNotFound(workerId);
        }

        var leases = reported
            .Select(lease => (Text: lease.LeaseId!, Id: LeaseId.TryParse(lease.LeaseId, out var id) ? id : (LeaseId?)null, Report: lease))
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
        foreach (var (text, id, report) in leases)
        {
            if (id is { } leaseId
                && jobs.Find(job => job.CurrentLease?.Id == leaseId) is { } job
                && job.CurrentLease!.WorkerId == workerId
                && job.ExtendLease(leaseId, now, settings.LeaseDuration, report.Progress, report.Message).IsSuccess)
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
