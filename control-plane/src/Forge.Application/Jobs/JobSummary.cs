using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// A job as listed by <see cref="ListJobs"/>: its state without payload, result, error message or attempts,
/// read straight from the jobs table. <c>ErrorCode</c> is the code of its last error, null when it has none.
/// </summary>
public sealed record JobSummary(
    JobId Id,
    JobType Type,
    JobStatus Status,
    int AttemptCount,
    int MaxAttempts,
    IReadOnlyDictionary<string, string>? Labels,
    string? ErrorCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);
