using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Workers;

/// <summary>Outcome of <see cref="DeregisterWorker"/>.</summary>
public abstract record DeregisterWorkerResult;

/// <summary>The worker is <see cref="WorkerStatus.Offline"/>.</summary>
public sealed record WorkerDeregistered(Worker Worker) : DeregisterWorkerResult;

/// <summary>No worker was ever registered with this id.</summary>
public sealed record WorkerNotFound(string WorkerId) : DeregisterWorkerResult;

/// <summary>The worker id is not valid: messages by field name (as in the worker protocol).</summary>
public sealed record WorkerDeregistrationInvalid(IReadOnlyDictionary<string, string[]> Errors) : DeregisterWorkerResult;

/// <summary>
/// Use case: a worker announces that it stops (F009). It becomes Offline; its leases are not released, they expire.
/// Deregistering an Offline worker again succeeds without change.
/// </summary>
public sealed class DeregisterWorker(IForgeDbContext db)
{
    public async Task<DeregisterWorkerResult> ExecuteAsync(string? workerId, CancellationToken cancellationToken = default)
    {
        if (!Worker.IsValidId(workerId))
        {
            var errors = new ValidationErrors();
            errors.Add(RegisterWorker.Fields.WorkerId, $"The worker id must have 1 to {Worker.MaxIdLength} printable ASCII characters, not only spaces.");
            return new WorkerDeregistrationInvalid(errors.ToDictionary());
        }

        var worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == workerId, cancellationToken);
        if (worker is null)
        {
            return new WorkerNotFound(workerId);
        }

        worker.Deregister();
        await db.SaveChangesAsync(cancellationToken);
        return new WorkerDeregistered(worker);
    }
}
