using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>A failed end of an attempt, as reported by its worker, not validated yet: <see cref="FailJob"/> checks it.</summary>
/// <param name="LeaseId">Lease of the attempt (fencing token), in its text form.</param>
/// <param name="Kind">Kind of failure; null when the worker did not give a known one.</param>
/// <param name="ErrorCode">Stable, machine-readable code of the error.</param>
/// <param name="ErrorMessage">Human-readable message of the error; none means empty.</param>
public sealed record FailJobCommand(string? LeaseId, FailureKind? Kind, string? ErrorCode, string? ErrorMessage);

/// <summary>
/// Use case: a worker reports that an attempt failed (F011). Under the current, unexpired lease of the job, ends the
/// attempt with the error (<see cref="Job.Fail"/>): a retryable failure queues the job again while attempts remain,
/// available after the delay of the <see cref="RetryPolicy"/> (F017), otherwise the job fails and keeps the error. Idempotent: replaying it under the same lease with the same kind succeeds
/// without effect. The message is cut to <see cref="MaxErrorMessageLength"/> characters.
/// </summary>
public sealed class FailJob(IForgeDbContext db, IClock clock, RetryPolicy retryPolicy, IRandom random)
{
    /// <summary>Maximum length of an error code.</summary>
    public const int MaxErrorCodeLength = 128;

    /// <summary>Length beyond which an error message is cut.</summary>
    public const int MaxErrorMessageLength = 4096;

    /// <summary>Field names of the errors, as in the worker protocol (<c>FailJobRequest</c>).</summary>
    public static class Fields
    {
        public const string LeaseId = "lease_id";
        public const string Kind = "kind";
        public const string ErrorCode = "error_code";
    }

    public async Task<ReportJobOutcomeResult> ExecuteAsync(FailJobCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new ValidationErrors();
        if (!LeaseId.TryParse(command.LeaseId, out var leaseId))
        {
            errors.Add(Fields.LeaseId, "The lease id must be a UUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx), as received with the job.");
        }

        if (command.Kind is null)
        {
            errors.Add(Fields.Kind, "The failure kind must be RETRYABLE, FATAL or CANCELLED.");
        }

        if (string.IsNullOrWhiteSpace(command.ErrorCode) || command.ErrorCode.Length > MaxErrorCodeLength)
        {
            errors.Add(Fields.ErrorCode, $"The error code must have 1 to {MaxErrorCodeLength} characters, not only spaces.");
        }

        if (errors.Count > 0)
        {
            return new JobOutcomeInvalid(errors.ToDictionary());
        }

        var kind = command.Kind!.Value;
        var error = new ExecutionError(command.ErrorCode!, Truncate(command.ErrorMessage ?? string.Empty));
        return await OptimisticConcurrency.RetryAsync(
            db,
            async token =>
            {
                var job = await JobLeases.FindAsync(db, leaseId, token);
                if (job is null)
                {
                    return JobLeases.Unknown(command.LeaseId!);
                }

                var transition = job.Fail(leaseId, kind, error, clock.UtcNow, retryPolicy, random.NextDouble());
                return await JobLeases.SaveAsync(db, job, command.LeaseId!, transition, token);
            },
            cancellationToken);
    }

    /// <summary>The message cut to <see cref="MaxErrorMessageLength"/> characters, without splitting a surrogate pair.</summary>
    internal static string Truncate(string message)
    {
        if (message.Length <= MaxErrorMessageLength)
        {
            return message;
        }

        var length = char.IsHighSurrogate(message[MaxErrorMessageLength - 1]) ? MaxErrorMessageLength - 1 : MaxErrorMessageLength;
        return message[..length];
    }
}
