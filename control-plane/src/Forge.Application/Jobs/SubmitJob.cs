using System.Text;
using System.Text.Json;
using Forge.Application.JobTypes;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>
/// Use case: validates a submission, then creates a queued job, persisted before returning (F006).
/// The job type must be in the catalogue, which gives the defaults and bounds of the submission (F014).
/// A submission with an idempotency key already used by the client creates nothing: it returns the
/// existing job when the submission is the same, a conflict otherwise. "The same" compares the
/// effective values (defaults applied), the payload as JSON (key order and whitespace ignored) and the job retried, if any
/// (F018): a submission and a retry never match.
/// </summary>
public sealed class SubmitJob(IForgeDbContext db, IClock clock, JobTypeCatalog catalog)
{
    public const int MaxLabels = LabelRules.MaxCount;

    public const int MaxLabelKeyLength = LabelRules.MaxKeyLength;

    public const int MaxLabelValueLength = LabelRules.MaxValueLength;

    public const int MaxIdempotencyKeyLength = 255;

    /// <summary>Field names of the errors, as in the public API.</summary>
    public static class Fields
    {
        public const string Type = "type";
        public const string Payload = "payload";
        public const string MaxAttempts = "maxAttempts";
        public const string TimeoutSeconds = "timeoutSeconds";
        public const string Labels = "labels";
        public const string IdempotencyKey = "Idempotency-Key";
    }

    /// <summary>Codes of the refusals that a client may handle, as in the public API.</summary>
    public static class ErrorCodes
    {
        /// <summary>The job type is missing from the catalogue: no worker is expected to execute it.</summary>
        public const string UnknownJobType = "unknown_job_type";
    }

    public async Task<SubmitJobResult> ExecuteAsync(SubmitJobCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new ValidationErrors();
        var submission = Validate(command, errors, out var unknownType);
        if (submission is null)
        {
            return new SubmissionInvalid(errors.ToDictionary(), unknownType ? ErrorCodes.UnknownJobType : null);
        }

        var key = command.IdempotencyKey;
        if (key is not null && await FindAsync(command.ClientId, key, cancellationToken) is { } existing)
        {
            return Replay(existing, submission);
        }

        var job = Job.Submit(
            submission.Type,
            submission.Payload,
            submission.MaxAttempts,
            submission.Timeout,
            submission.Labels,
            command.ClientId,
            key,
            clock.UtcNow,
            submission.RetryOf);
        db.Jobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return new JobSubmitted(job);
        }
        catch (DbUpdateException) when (key is not null)
        {
            // Most likely a concurrent submission with the same key won the unique index
            // (client_id, idempotency_key): answer as a replay of that job.
            db.Jobs.Entry(job).State = EntityState.Detached;
            if (await FindAsync(command.ClientId, key, cancellationToken) is { } winner)
            {
                return Replay(winner, submission);
            }

            throw;
        }
    }

    /// <summary>
    /// The submission with its defaults applied, or null with the errors. The bounds that depend on the job type are
    /// checked only when the type is in the catalogue; <paramref name="unknownType"/> tells when it is not.
    /// </summary>
    private Submission? Validate(SubmitJobCommand command, ValidationErrors errors, out bool unknownType)
    {
        unknownType = false;
        JobTypeDefinition? definition = null;
        if (command.Type is null)
        {
            errors.Add(Fields.Type, "The job type is required.");
        }
        else if (!JobType.TryParse(command.Type, out var type))
        {
            errors.Add(Fields.Type, $"The job type must be formatted 'domain.action[.vN]' in lower case, in at most {JobType.MaxLength} characters.");
        }
        else if (!catalog.TryGet(type, out definition))
        {
            unknownType = true;
            errors.Add(Fields.Type, $"The job type '{type}' is not in the catalogue: no worker executes it.");
        }

        var payload = command.Payload;
        if (payload is null || payload.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            errors.Add(Fields.Payload, "The payload is required.");
        }
        else if (payload.Value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(Fields.Payload, "The payload must be a JSON object.");
        }
        else
        {
            // Without a known type, only the ceiling of every type applies.
            var maxPayloadBytes = definition?.MaxPayloadBytes ?? JobTypeCatalog.PayloadBytesCeiling;
            if (Encoding.UTF8.GetByteCount(payload.Value.GetRawText()) > maxPayloadBytes)
            {
                errors.Add(Fields.Payload, $"The payload must not exceed {maxPayloadBytes} bytes; pass larger data as an artifact.");
            }
        }

        if (command.MaxAttempts < JobTypeCatalog.MinMaxAttempts
            || (definition is not null && command.MaxAttempts > definition.MaxMaxAttempts))
        {
            errors.Add(
                Fields.MaxAttempts,
                definition is null
                    ? $"The maximum number of attempts must be at least {JobTypeCatalog.MinMaxAttempts}."
                    : $"The maximum number of attempts must be between {JobTypeCatalog.MinMaxAttempts} and {definition.MaxMaxAttempts}.");
        }

        if (command.TimeoutSeconds is < JobTypeCatalog.MinTimeoutSeconds or > JobTypeCatalog.MaxTimeoutSeconds)
        {
            errors.Add(
                Fields.TimeoutSeconds,
                $"The timeout must be between {JobTypeCatalog.MinTimeoutSeconds} and {JobTypeCatalog.MaxTimeoutSeconds} seconds.");
        }

        var labels = LabelRules.Validate(command.Labels, Fields.Labels, errors);
        ValidateIdempotencyKey(command.IdempotencyKey, errors);

        return errors.Count == 0
            ? new Submission(
                definition!.Type,
                payload!.Value,
                command.MaxAttempts ?? definition.DefaultMaxAttempts,
                command.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds)
                    : command.RetryOf is null ? definition.DefaultTimeout
                    : null,
                labels,
                command.RetryOf)
            : null;
    }

    private static void ValidateIdempotencyKey(string? key, ValidationErrors errors)
    {
        if (key is not null
            && (key.Length is 0 or > MaxIdempotencyKeyLength
                || string.IsNullOrWhiteSpace(key)
                || key.Any(c => c is < ' ' or > '~')))
        {
            errors.Add(Fields.IdempotencyKey, $"The idempotency key must have 1 to {MaxIdempotencyKeyLength} printable ASCII characters, not only spaces.");
        }
    }

    private Task<Job?> FindAsync(string clientId, string key, CancellationToken cancellationToken) =>
        db.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.ClientId == clientId && job.IdempotencyKey == key, cancellationToken);

    private static SubmitJobResult Replay(Job existing, Submission submission) =>
        submission.Matches(existing) ? new JobAlreadySubmitted(existing) : new IdempotencyKeyConflict(existing);

    /// <summary>A valid submission, with its defaults applied.</summary>
    private sealed record Submission(
        JobType Type,
        JsonElement Payload,
        int MaxAttempts,
        TimeSpan? Timeout,
        IReadOnlyDictionary<string, string>? Labels,
        JobId? RetryOf)
    {
        public bool Matches(Job job) =>
            job.Type == Type
            && JsonElement.DeepEquals(job.Payload, Payload)
            && job.MaxAttempts == MaxAttempts
            && job.Timeout == Timeout
            && SameLabels(job.Labels, Labels)
            && job.RetryOf == RetryOf;

        // No labels and an empty set of labels are the same (Job.Submit stores both as null).
        private static bool SameLabels(IReadOnlyDictionary<string, string>? stored, IReadOnlyDictionary<string, string>? submitted) =>
            (stored?.Count ?? 0) == (submitted?.Count ?? 0)
            && (stored is null || stored.All(label => submitted!.TryGetValue(label.Key, out var value) && value == label.Value));
    }
}
