using Forge.Domain.Artifacts;

namespace Forge.Application.Artifacts;

/// <summary>Outcome of <see cref="UploadArtifact"/>.</summary>
public abstract record UploadArtifactResult;

/// <summary>The artifact is stored, content and metadata.</summary>
public sealed record ArtifactUploaded(Artifact Artifact) : UploadArtifactResult;

/// <summary>The content exceeds the maximum size: nothing is stored.</summary>
public sealed record ArtifactTooLarge(long MaxSizeBytes) : UploadArtifactResult;

/// <summary>The upload is invalid: messages by field (request header). Nothing is stored.</summary>
public sealed record UploadInvalid(IReadOnlyDictionary<string, string[]> Errors) : UploadArtifactResult;
