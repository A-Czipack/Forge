using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>Use case: reads a job with its attempts, untracked (F007).</summary>
public sealed class GetJob(IForgeDbContext db)
{
    /// <returns>The job, or null when no job has this id.</returns>
    public Task<Job?> ExecuteAsync(JobId id, CancellationToken cancellationToken = default) =>
        db.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == id, cancellationToken);
}
