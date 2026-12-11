using System.ComponentModel;
using Forge.Domain.Jobs;

namespace Forge.Api.Jobs;

/// <summary>Job whose cancellation <c>POST /api/v1/jobs/{id}/cancel</c> accepted.</summary>
public sealed record CancelJobResponse(
    [property: Description("Job id.")] Guid Id,
    [property: Description("Status after the request: Cancelled for a job that was queued (or already Cancelled), Running for a job "
        + "in progress until its worker stops it.")] JobStatus Status,
    [property: Description("True when the cancellation of a running job was requested from its worker.")] bool CancelRequested)
{
    public static CancelJobResponse From(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(job.Id.Value, job.Status, job.CancelRequested);
    }
}
