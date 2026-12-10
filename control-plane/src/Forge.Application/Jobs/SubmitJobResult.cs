using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>Outcome of <see cref="SubmitJob"/>.</summary>
public abstract record SubmitJobResult;

/// <summary>A new job was created and queued.</summary>
public sealed record JobSubmitted(Job Job) : SubmitJobResult;

/// <summary>The idempotency key was already used with the same submission: <paramref name="Job"/> is the existing job.</summary>
public sealed record JobAlreadySubmitted(Job Job) : SubmitJobResult;

/// <summary>The idempotency key was already used with a different submission, by <paramref name="Existing"/>.</summary>
public sealed record IdempotencyKeyConflict(Job Existing) : SubmitJobResult;

/// <summary>
/// The submission is invalid: messages by field name (as in the public API), and the code of the refusal when a client
/// may handle it (<see cref="SubmitJob.ErrorCodes"/>), null otherwise.
/// </summary>
public sealed record SubmissionInvalid(IReadOnlyDictionary<string, string[]> Errors, string? Code = null) : SubmitJobResult;
