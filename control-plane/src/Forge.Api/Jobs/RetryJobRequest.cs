using System.ComponentModel;

namespace Forge.Api.Jobs;

/// <summary>Body of <c>POST /api/v1/jobs/{id}/retry</c>, optional.</summary>
public sealed record RetryJobRequest(
    [property: Description("Maximum number of attempts of the new job, from 1 to the maxMaxAttempts of the job type. Default: the maxAttempts of the failed job.")]
    int? MaxAttempts = null);
