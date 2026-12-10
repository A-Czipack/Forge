namespace Forge.Application.Artifacts;

/// <summary>Upload of an artifact, as received.</summary>
/// <param name="Content">Content, read once as a stream.</param>
/// <param name="ContentType">Media type; none means <see cref="UploadArtifact.DefaultContentType"/>.</param>
/// <param name="FileName">File name, optional; empty means none.</param>
/// <param name="DeclaredLength">Length announced by the client, if any (Content-Length).</param>
public sealed record UploadArtifactCommand(Stream Content, string? ContentType, string? FileName, long? DeclaredLength);
