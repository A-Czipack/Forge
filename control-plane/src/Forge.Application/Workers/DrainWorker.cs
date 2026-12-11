using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Workers;

/// <summary>Outcome of <see cref="DrainWorker"/>.</summary>
public abstract record DrainWorkerResult;

/// <summary>The worker is <see cref="WorkerStatus.Draining"/>.</summary>
public sealed record WorkerDraining(Worker Worker) : DrainWorkerResult;

/// <summary>No worker is registered with this id, or it is <see cref="WorkerStatus.Offline"/>: it must register again.</summary>
public sealed record DrainWorkerNotFound(string WorkerId) : DrainWorkerResult;

/// <summary>The worker id is not valid: messages by field name (as in the worker protocol).</summary>
public sealed record DrainWorkerInvalid(IReadOnlyDictionary<string, string[]> Errors) : DrainWorkerResult;

/// <summary>
/// Use case: a worker announces that it drains before stopping (F022). It becomes <see cref="WorkerStatus.Draining"/>: no
/// more job is leased to it, its pending long poll ends without job (<see cref="Jobs.LeaseJobs"/>), and it goes on with its
/// heartbeats and reports. Draining a Draining worker again succeeds without change.
/// </summary>
public sealed class DrainWorker(IForgeDbContext db)
{
    public async Task<DrainWorkerResult> ExecuteAsync(string? workerId, CancellationToken cancellationToken = default)
    {
        if (!Worker.IsValidId(workerId))
        {
            var errors = new ValidationErrors();
            errors.Add(RegisterWorker.Fields.WorkerId, $"The worker id must have 1 to {Worker.MaxIdLength} printable ASCII characters, not only spaces.");
            return new DrainWorkerInvalid(errors.ToDictionary());
        }

        var worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == workerId, cancellationToken);
        if (worker is null || !worker.Drain())
        {
            return new DrainWorkerNotFound(workerId);
        }

        await db.SaveChangesAsync(cancellationToken);
        return new WorkerDraining(worker);
    }
}
