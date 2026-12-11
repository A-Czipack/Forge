using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.JobTypes;

/// <summary>A job type of the catalogue and the number of <see cref="WorkerStatus.Online"/> workers declaring it.</summary>
public sealed record JobTypeSummary(JobTypeDefinition Definition, int OnlineWorkers);

/// <summary>
/// Use case: lists the job type catalogue, by name in ordinal order, with the online workers of each type (F014).
/// Job types declared by workers but missing from the catalogue are not listed. There are few workers: counted in memory.
/// </summary>
public sealed class ListJobTypes(IForgeDbContext db, JobTypeCatalog catalog)
{
    public async Task<IReadOnlyList<JobTypeSummary>> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var declared = await db.Workers.AsNoTracking()
            .Where(worker => worker.Status == WorkerStatus.Online)
            .Select(worker => worker.JobTypes)
            .ToListAsync(cancellationToken);
        var online = declared
            .SelectMany(types => types)
            .CountBy(type => type)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return [.. catalog.Types.Select(definition => new JobTypeSummary(definition, online.GetValueOrDefault(definition.Type)))];
    }
}
