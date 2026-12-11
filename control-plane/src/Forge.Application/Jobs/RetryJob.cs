using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>A manual retry of a failed job, as received from a client, not validated yet: <see cref="RetryJob"/> checks it.</summary>
/// <param name="JobId">The job to retry: it must be <see cref="JobStatus.Failed"/>.</param>
/// <param name="MaxAttempts">Maximum number of attempts of the new job; the one of the failed job when not given.</param>
/// <param name="IdempotencyKey">Key making the retry idempotent, under the same rules as a submission.</param>
public sealed record RetryJobCommand(JobId JobId, int? MaxAttempts, string? IdempotencyKey);

/// <summary>Outcome of <see cref="RetryJob"/>.</summary>
public abstract record RetryJobResult;

/// <summary>No job has the id to retry.</summary>
public sealed record RetriedJobNotFound : RetryJobResult;

/// <summary>The job to retry is not <see cref="JobStatus.Failed"/>: <paramref name="Job"/> is as found, unchanged.</summary>
public sealed record RetriedJobNotFailed(Job Job) : RetryJobResult;

/// <summary>
/// The failed job was found and its retry submitted: <paramref name="Submission"/> tells whether a new job was created
/// (<see cref="JobSubmitted"/>), found by its idempotency key, or refused.
/// </summary>
public sealed record RetrySubmitted(Job Original, SubmitJobResult Submission) : RetryJobResult;

/// <summary>
/// Use case: retries a <see cref="JobStatus.Failed"/> job by submitting a new job linked to it (<see cref="Job.RetryOf"/>),
/// with the same type, payload, labels, timeout and client, and its maximum number of attempts unless the command gives
/// one (F018). The failed job is left as it is: a terminal status stays final. The new job goes through
/// <see cref="SubmitJob"/>: it is validated against the current catalogue, and the idempotency key follows the rules of a
/// submission (the same retry is the same failed job with the same effective maximum number of attempts).
/// </summary>
public sealed class RetryJob(IForgeDbContext db, SubmitJob submitJob)
{
    public async Task<RetryJobResult> ExecuteAsync(RetryJobCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var original = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == command.JobId, cancellationToken);
        if (original is null)
        {
            return new RetriedJobNotFound();
        }

        if (original.Status != JobStatus.Failed)
        {
            return new RetriedJobNotFailed(original);
        }

        var submission = new SubmitJobCommand(
            original.ClientId,
            original.Type.Value,
            original.Payload,
            command.MaxAttempts ?? original.MaxAttempts,
            original.Timeout is { } timeout ? (int)timeout.TotalSeconds : null,
            original.Labels?.ToDictionary(label => label.Key, label => (string?)label.Value, StringComparer.Ordinal),
            command.IdempotencyKey,
            original.Id);
        return new RetrySubmitted(original, await submitJob.ExecuteAsync(submission, cancellationToken));
    }
}
