using Forge.Domain.Artifacts;

namespace Forge.Application.Artifacts;

/// <summary>
/// Storage of the artifact contents (ADR-0009): the file system for the MVP, S3 compatible later (F030).
/// The metadata live in the database (<see cref="IForgeDbContext.Artifacts"/>).
/// </summary>
public interface IArtifactStore
{
    /// <summary>
    /// Writes the content of a new artifact from <paramref name="content"/>, streamed, computing its size and SHA-256.
    /// The content becomes readable only once completely written. On any failure, cancellation or excess
    /// over <paramref name="maxSizeBytes"/>, nothing is left in the store.
    /// </summary>
    /// <returns>The stored content, or null when the content exceeds <paramref name="maxSizeBytes"/>.</returns>
    Task<StoredContent?> WriteAsync(ArtifactId id, Stream content, long maxSizeBytes, CancellationToken cancellationToken = default);

    /// <summary>Opens the content stored under <paramref name="storageKey"/>, to be read as a stream.</summary>
    Stream OpenRead(string storageKey);

    /// <summary>Deletes the content stored under <paramref name="storageKey"/>, if any.</summary>
    void Delete(string storageKey);
}

/// <summary>Content of an artifact written to the <see cref="IArtifactStore"/>.</summary>
/// <param name="StorageKey">Key to read it back.</param>
/// <param name="SizeBytes">Size of the content.</param>
/// <param name="Sha256">SHA-256 of the content, in lowercase hexadecimal.</param>
public sealed record StoredContent(string StorageKey, long SizeBytes, string Sha256);
