using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// A job as listed by <see cref="ListJobs"/>: its state without payload, result, error or attempts,
/// read straight from the jobs table.
/// </summary>
public sealed record JobSummary(
    JobId Id,
    JobType Type,
    JobStatus Status,
    int AttemptCount,
    int MaxAttempts,
    IReadOnlyDictionary<string, string>? Labels,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);
