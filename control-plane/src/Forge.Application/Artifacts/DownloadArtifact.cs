using Forge.Domain.Artifacts;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Artifacts;

/// <summary>Use case: reads the metadata of an artifact and opens its content, streamed (F008).</summary>
public sealed class DownloadArtifact(IForgeDbContext db, IArtifactStore store)
{
    /// <returns>The artifact and its content, to be disposed by the caller; null when no artifact has this id.</returns>
    public async Task<ArtifactContent?> ExecuteAsync(ArtifactId id, CancellationToken cancellationToken = default)
    {
        var artifact = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        return artifact is null ? null : new ArtifactContent(artifact, store.OpenRead(artifact.StorageKey));
    }
}

/// <summary>An artifact with its content opened for reading.</summary>
public sealed record ArtifactContent(Artifact Artifact, Stream Content);
