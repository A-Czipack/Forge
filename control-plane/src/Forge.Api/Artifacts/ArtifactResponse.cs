using System.ComponentModel;
using Forge.Domain.Artifacts;

namespace Forge.Api.Artifacts;

/// <summary>Artifact stored by <c>POST /api/v1/artifacts</c>.</summary>
public sealed record ArtifactResponse(
    [property: Description("Artifact id (UUIDv7).")] Guid Id,
    [property: Description("Reference of the artifact in job payloads and results: artifact://{id}.")] string Uri,
    [property: Description("Size of the content, in bytes.")] long SizeBytes,
    [property: Description("SHA-256 of the content, in lowercase hexadecimal; also the ETag of the download.")] string Sha256,
    [property: Description("Media type of the content, as uploaded (application/octet-stream when none was given).")] string ContentType)
{
    public static ArtifactResponse From(Artifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return new(artifact.Id.Value, artifact.Uri, artifact.SizeBytes, artifact.Sha256, artifact.ContentType);
    }
}
