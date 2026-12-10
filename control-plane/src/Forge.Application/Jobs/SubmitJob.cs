using System.Text;
using System.Text.Json;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>
/// Use case: validates a submission, then creates a queued job, persisted before returning (F006).
/// A submission with an idempotency key already used by the client creates nothing: it returns the
/// existing job when the submission is the same, a conflict otherwise. "The same" compares the
/// effective values (defaults applied) and the payload as JSON (key order and whitespace ignored).
/// </summary>
public sealed class SubmitJob(IForgeDbContext db, IClock clock)
{
    /// <summary>Attempts of a job whose submission gives none.</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>Bounds of <see cref="SubmitJobCommand.MaxAttempts"/>, until the job type catalogue (F014).</summary>
    public const int MinMaxAttempts = 1;

    /// <inheritdoc cref="MinMaxAttempts"/>
    public const int MaxMaxAttempts = 10;

    /// <summary>Bounds of <see cref="SubmitJobCommand.TimeoutSeconds"/>: one second to 24 hours.</summary>
    public const int MinTimeoutSeconds = 1;

    /// <inheritdoc cref="MinTimeoutSeconds"/>
    public const int MaxTimeoutSeconds = 86_400;

    /// <summary>Maximum size of the payload, as UTF-8 JSON: 1 MiB. Larger data goes through an artifact.</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    public const int MaxLabels = 20;

    public const int MaxLabelKeyLength = 63;

    public const int MaxLabelValueLength = 256;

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

    public async Task<SubmitJobResult> ExecuteAsync(SubmitJobCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new Errors();
        var submission = Validate(command, errors);
        if (submission is null)
        {
            return new SubmissionInvalid(errors.ToDictionary());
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
            clock.UtcNow);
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

    private static Submission? Validate(SubmitJobCommand command, Errors errors)
    {
        JobType? type = null;
        if (command.Type is null)
        {
            errors.Add(Fields.Type, "The job type is required.");
        }
        else if (!JobType.TryParse(command.Type, out type))
        {
            errors.Add(Fields.Type, $"The job type must be formatted 'domain.action[.vN]' in lower case, in at most {JobType.MaxLength} characters.");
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
        else if (Encoding.UTF8.GetByteCount(payload.Value.GetRawText()) > MaxPayloadBytes)
        {
            errors.Add(Fields.Payload, $"The payload must not exceed {MaxPayloadBytes} bytes; pass larger data as an artifact.");
        }

        var maxAttempts = command.MaxAttempts ?? DefaultMaxAttempts;
        if (maxAttempts is < MinMaxAttempts or > MaxMaxAttempts)
        {
            errors.Add(Fields.MaxAttempts, $"The maximum number of attempts must be between {MinMaxAttempts} and {MaxMaxAttempts}.");
        }

        if (command.TimeoutSeconds is < MinTimeoutSeconds or > MaxTimeoutSeconds)
        {
            errors.Add(Fields.TimeoutSeconds, $"The timeout must be between {MinTimeoutSeconds} and {MaxTimeoutSeconds} seconds.");
        }

        var labels = ValidateLabels(command.Labels, errors);
        ValidateIdempotencyKey(command.IdempotencyKey, errors);

        return errors.Count == 0
            ? new Submission(
                type!,
                payload!.Value,
                maxAttempts,
                command.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                labels)
            : null;
    }

    private static Dictionary<string, string>? ValidateLabels(IReadOnlyDictionary<string, string?>? labels, Errors errors)
    {
        if (labels is null || labels.Count == 0)
        {
            return null;
        }

        if (labels.Count > MaxLabels)
        {
            errors.Add(Fields.Labels, $"At most {MaxLabels} labels are allowed.");
        }

        var valid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in labels)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxLabelKeyLength)
            {
                errors.Add(Fields.Labels, $"The label key '{key}' must have 1 to {MaxLabelKeyLength} characters, not only spaces.");
            }
            else if (value is null || value.Length > MaxLabelValueLength)
            {
                errors.Add(Fields.Labels, $"The value of the label '{key}' must be a string of at most {MaxLabelValueLength} characters.");
            }
            else
            {
                valid.Add(key, value);
            }
        }

        return valid;
    }

    private static void ValidateIdempotencyKey(string? key, Errors errors)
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
        IReadOnlyDictionary<string, string>? Labels)
    {
        public bool Matches(Job job) =>
            job.Type == Type
            && JsonElement.DeepEquals(job.Payload, Payload)
            && job.MaxAttempts == MaxAttempts
            && job.Timeout == Timeout
            && SameLabels(job.Labels, Labels);

        // No labels and an empty set of labels are the same (Job.Submit stores both as null).
        private static bool SameLabels(IReadOnlyDictionary<string, string>? stored, IReadOnlyDictionary<string, string>? submitted) =>
            (stored?.Count ?? 0) == (submitted?.Count ?? 0)
            && (stored is null || stored.All(label => submitted!.TryGetValue(label.Key, out var value) && value == label.Value));
    }

    private sealed class Errors
    {
        private readonly Dictionary<string, List<string>> _messages = new(StringComparer.Ordinal);

        public int Count => _messages.Count;

        public void Add(string field, string message)
        {
            if (!_messages.TryGetValue(field, out var messages))
            {
                _messages[field] = messages = [];
            }

            messages.Add(message);
        }

        public Dictionary<string, string[]> ToDictionary() =>
            _messages.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }
}
