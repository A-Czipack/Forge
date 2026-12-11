using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Workers;

/// <summary>
/// Use case: one pass of the worker liveness tracker (F016). Marks <see cref="WorkerStatus.Offline"/> the Online or Draining
/// workers without sign of life for longer than <see cref="WorkerSettings.OfflineAfter"/>. Informational: their jobs are
/// not touched, their leases expire. Such a worker that calls again is told it is unknown and registers again.
/// Returns the workers marked offline.
/// </summary>
/// <remarks>
/// Workers have no concurrency check: a worker registering again while the pass saves may be marked offline right after;
/// its next call is refused and it registers once more.
/// </remarks>
public sealed class MarkSilentWorkersOffline(IForgeDbContext db, IClock clock, WorkerSettings settings)
{
    public async Task<IReadOnlyList<Worker>> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        var silentSince = now - settings.OfflineAfter;
        var silent = await db.Workers
            .Where(worker => worker.Status != WorkerStatus.Offline && worker.LastHeartbeatAt < silentSince)
            .OrderBy(worker => worker.Id)
            .ToListAsync(cancellationToken);

        List<Worker> offline = [.. silent.Where(worker => worker.GoOfflineIfSilent(now, settings.OfflineAfter))];
        if (offline.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return offline;
    }
}
