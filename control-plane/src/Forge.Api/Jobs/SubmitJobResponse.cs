using System.ComponentModel;
using Forge.Domain.Jobs;

namespace Forge.Api.Jobs;

/// <summary>Job accepted by <c>POST /api/v1/jobs</c>, new or found by its idempotency key.</summary>
public sealed record SubmitJobResponse(
    [property: Description("Job id (UUIDv7).")] Guid Id,
    [property: Description("Current status of the job: Queued for a new job.")] JobStatus Status,
    [property: Description("Submission time, UTC.")] DateTimeOffset CreatedAt)
{
    public static SubmitJobResponse From(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(job.Id.Value, job.Status, job.CreatedAt);
    }
}
