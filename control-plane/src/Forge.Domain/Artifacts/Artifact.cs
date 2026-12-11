using Forge.Domain.Jobs;

namespace Forge.Domain.Artifacts;

/// <summary>
/// File stored by Forge, input or output of a job, referenced as <c>artifact://{id}</c> (ADR-0009).
/// Immutable: its content and metadata never change once it is stored.
/// </summary>
public sealed class Artifact
{
    /// <summary>Scheme of the artifact URIs carried by payloads and results.</summary>
    public const string UriScheme = "artifact";

    /// <summary>Length of a SHA-256 in lowercase hexadecimal.</summary>
    public const int Sha256Length = 64;

    private Artifact(
        ArtifactId id,
        string storageKey,
        long sizeBytes,
        string sha256,
        string contentType,
        string? fileName,
        JobId? producedByJobId,
        DateTimeOffset createdAt)
    {
        Id = id;
        StorageKey = storageKey;
        SizeBytes = sizeBytes;
        Sha256 = sha256;
        ContentType = contentType;
        FileName = fileName;
        ProducedByJobId = producedByJobId;
        CreatedAt = createdAt;
    }

    public ArtifactId Id { get; }

    /// <summary>URI of the artifact in payloads and results: <c>artifact://{id}</c>.</summary>
    public string Uri => $"{UriScheme}://{Id}";

    /// <summary>Key of the content in the artifact store; opaque outside of it.</summary>
    public string StorageKey { get; }

    public long SizeBytes { get; }

    /// <summary>SHA-256 of the content, in lowercase hexadecimal.</summary>
    public string Sha256 { get; }

    /// <summary>Media type given when the artifact was uploaded.</summary>
    public string ContentType { get; }

    /// <summary>File name given when the artifact was uploaded, if any.</summary>
    public string? FileName { get; }

    /// <summary>Job whose attempt uploaded the artifact (<c>X-Forge-Job-Id</c>), if any; null once that job is purged.</summary>
    public JobId? ProducedByJobId { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>Records an artifact whose content was just written to the artifact store.</summary>
    public static Artifact Create(
        ArtifactId id,
        string storageKey,
        long sizeBytes,
        string sha256,
        string contentType,
        string? fileName,
        JobId? producedByJobId,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes);
        if (sha256 is null || sha256.Length != Sha256Length || !sha256.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("Expected a SHA-256 in lowercase hexadecimal.", nameof(sha256));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (fileName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        }

        Time.EnsureUtc(now, nameof(now));
        return new Artifact(id, storageKey, sizeBytes, sha256, contentType, fileName, producedByJobId, now);
    }
}
