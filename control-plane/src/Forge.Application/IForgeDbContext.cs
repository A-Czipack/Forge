using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Forge.Application;

/// <summary>
/// Access of the use cases to the persisted aggregates (ADR-0014): EF Core is the repository and
/// the unit of work. Implemented by <c>ForgeDbContext</c> (Forge.Infrastructure), one per scope.
/// </summary>
public interface IForgeDbContext
{
    /// <summary>
    /// Jobs, always loaded with their attempts. A save of a job that changed in storage since it
    /// was read fails with <see cref="DbUpdateConcurrencyException"/> (optimistic concurrency on <c>row_version</c>).
    /// </summary>
    DbSet<Job> Jobs { get; }

    /// <summary>Metadata of the artifacts; their content is in the <see cref="Artifacts.IArtifactStore"/>. Never updated.</summary>
    DbSet<Artifact> Artifacts { get; }

    /// <summary>Registered workers, Offline ones included (F009). No concurrency check: the latest save wins.</summary>
    DbSet<Worker> Workers { get; }

    /// <summary>Entities tracked by the context: cleared to try a use case again from a fresh read after a concurrency conflict.</summary>
    ChangeTracker ChangeTracker { get; }

    /// <summary>Commits the changes of the tracked aggregates in one transaction.</summary>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
