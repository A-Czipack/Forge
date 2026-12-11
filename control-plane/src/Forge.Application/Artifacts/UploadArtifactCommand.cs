namespace Forge.Application.Artifacts;

/// <summary>Upload of an artifact, as received.</summary>
/// <param name="Content">Content, read once as a stream.</param>
/// <param name="ContentType">Media type; none means <see cref="UploadArtifact.DefaultContentType"/>.</param>
/// <param name="FileName">File name, optional; empty means none.</param>
/// <param name="DeclaredLength">Length announced by the client, if any (Content-Length).</param>
/// <param name="JobId">Id of the job producing the artifact, as received (<c>X-Forge-Job-Id</c>), optional; empty means none.</param>
public sealed record UploadArtifactCommand(Stream Content, string? ContentType, string? FileName, long? DeclaredLength, string? JobId);
