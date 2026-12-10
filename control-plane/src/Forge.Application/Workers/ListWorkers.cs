using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Workers;

/// <summary>
/// Use case: lists every registered worker, Offline ones included, untracked (F009, for diagnosis).
/// Sorted by id in ordinal order, whatever the collation of the database: there are few workers, sorted in memory.
/// </summary>
public sealed class ListWorkers(IForgeDbContext db)
{
    public async Task<IReadOnlyList<Worker>> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var workers = await db.Workers.AsNoTracking().ToListAsync(cancellationToken);
        return [.. workers.OrderBy(worker => worker.Id, StringComparer.Ordinal)];
    }
}
