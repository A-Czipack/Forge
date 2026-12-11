using System.Net.Http.Headers;
using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Artifacts;

/// <summary>
/// Use case: stores the content of a new artifact, streamed, then records its metadata (F008).
/// The artifact exists only once both are done: a failure or an interruption leaves neither.
/// </summary>
public sealed class UploadArtifact(IForgeDbContext db, IArtifactStore store, ArtifactLimits limits, IClock clock)
{
    /// <summary>Media type of an artifact uploaded without one.</summary>
    public const string DefaultContentType = "application/octet-stream";

    public const int MaxContentTypeLength = 255;

    public const int MaxFileNameLength = 255;

    /// <summary>Field names of the errors, as in the public API (request headers).</summary>
    public static class Fields
    {
        public const string ContentType = "Content-Type";
        public const string FileName = "X-Forge-Filename";
        public const string JobId = "X-Forge-Job-Id";
    }

    public async Task<UploadArtifactResult> ExecuteAsync(UploadArtifactCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new ValidationErrors();
        var contentType = ValidateContentType(command.ContentType, errors);
        var fileName = ValidateFileName(command.FileName, errors);
        var producedByJobId = await ValidateJobIdAsync(command.JobId, errors, cancellationToken);
        if (errors.Count > 0)
        {
            return new UploadInvalid(errors.ToDictionary());
        }

        if (command.DeclaredLength > limits.MaxSizeBytes)
        {
            return new ArtifactTooLarge(limits.MaxSizeBytes);
        }

        var id = ArtifactId.New(clock.UtcNow);
        var stored = await store.WriteAsync(id, command.Content, limits.MaxSizeBytes, cancellationToken);
        if (stored is null)
        {
            return new ArtifactTooLarge(limits.MaxSizeBytes);
        }

        var artifact = Artifact.Create(id, stored.StorageKey, stored.SizeBytes, stored.Sha256, contentType, fileName, producedByJobId, clock.UtcNow);
        db.Artifacts.Add(artifact);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Without its metadata the content is unreachable: do not leave it behind.
            store.Delete(stored.StorageKey);
            throw;
        }

        return new ArtifactUploaded(artifact);
    }

    private static string ValidateContentType(string? contentType, ValidationErrors errors)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return DefaultContentType;
        }

        var value = contentType.Trim();
        if (value.Length > MaxContentTypeLength
            || !MediaTypeHeaderValue.TryParse(value, out var mediaType)
            || mediaType.MediaType is null
            || !mediaType.MediaType.Contains('/', StringComparison.Ordinal))
        {
            errors.Add(Fields.ContentType, $"The content type must be a media type such as 'text/csv', in at most {MaxContentTypeLength} characters.");
        }

        return value;
    }

    /// <summary>The job producing the artifact: checked before the content is read, so that an unknown job stores nothing.</summary>
    private async Task<JobId?> ValidateJobIdAsync(string? jobId, ValidationErrors errors, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(jobId))
        {
            return null;
        }

        if (!Guid.TryParseExact(jobId, "D", out var value) || value == Guid.Empty)
        {
            errors.Add(Fields.JobId, "The job id must be a UUID such as '01a26039-0f03-7177-b170-d9abf7b1041d'.");
            return null;
        }

        var id = new JobId(value);
        if (!await db.Jobs.AsNoTracking().IgnoreAutoIncludes().AnyAsync(job => job.Id == id, cancellationToken))
        {
            errors.Add(Fields.JobId, $"No job has the id {value}.");
            return null;
        }

        return id;
    }

    private static string? ValidateFileName(string? fileName, ValidationErrors errors)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        if (fileName.Length > MaxFileNameLength
            || string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || fileName.Any(c => c is '/' or '\\' || char.IsControl(c)))
        {
            errors.Add(Fields.FileName, $"The file name must have 1 to {MaxFileNameLength} characters, without path separator or control character.");
        }

        return fileName;
    }
}
