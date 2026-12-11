using System.ComponentModel;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;

namespace Forge.Api.Jobs;

/// <summary>A page of jobs returned by <c>GET /api/v1/jobs</c>.</summary>
public sealed record JobListResponse(
    [property: Description("Jobs of the page, most recent first.")] IReadOnlyList<JobSummaryResponse> Items,
    [property: Description("Opaque cursor of the next page, to pass as is in 'cursor' with the same filters; null on the last page.")] string? NextCursor)
{
    public static JobListResponse From(JobPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new([.. page.Jobs.Select(JobSummaryResponse.From)], page.NextCursor?.ToString());
    }
}

/// <summary>A job in a list: its state, without payload, result, error message or attempts (see <c>GET /api/v1/jobs/{id}</c>).</summary>
public sealed record JobSummaryResponse(
    [property: Description("Job id (UUIDv7).")] Guid Id,
    [property: Description("Job type, e.g. 'csv.transform'.")] string Type,
    [property: Description("Current status of the job.")] JobStatus Status,
    [property: Description("Number of attempts started so far.")] int AttemptCount,
    [property: Description("Maximum number of attempts.")] int MaxAttempts,
    [property: Description("Key/value pairs classifying the job, as submitted; null when it has none.")] IReadOnlyDictionary<string, string>? Labels,
    [property: Description("Code of the last error of the job, e.g. 'LeaseExpired', whatever its status; null when no attempt has failed.")] string? ErrorCode,
    [property: Description("Submission time, UTC.")] DateTimeOffset CreatedAt,
    [property: Description("Start of the first attempt, UTC; null until then.")] DateTimeOffset? StartedAt,
    [property: Description("Time the job reached a terminal status, UTC; null until then.")] DateTimeOffset? FinishedAt)
{
    public static JobSummaryResponse From(JobSummary job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(
            job.Id.Value,
            job.Type.Value,
            job.Status,
            job.AttemptCount,
            job.MaxAttempts,
            job.Labels,
            job.ErrorCode,
            job.CreatedAt,
            job.StartedAt,
            job.FinishedAt);
    }
}
