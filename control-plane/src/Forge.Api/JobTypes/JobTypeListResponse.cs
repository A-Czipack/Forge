using System.ComponentModel;
using Forge.Application.JobTypes;

namespace Forge.Api.JobTypes;

/// <summary>The job types returned by <c>GET /api/v1/job-types</c>.</summary>
public sealed record JobTypeListResponse(
    [property: Description("Every job type of the catalogue, by type.")] IReadOnlyList<JobTypeResponse> Items)
{
    public static JobTypeListResponse From(IEnumerable<JobTypeSummary> jobTypes)
    {
        ArgumentNullException.ThrowIfNull(jobTypes);
        return new([.. jobTypes.Select(JobTypeResponse.From)]);
    }
}

/// <summary>A job type of the catalogue.</summary>
public sealed record JobTypeResponse(
    [property: Description("Name of the job type, e.g. 'csv.transform'.")] string Type,
    [property: Description("Maximum number of attempts of a job whose submission gives none.")] int DefaultMaxAttempts,
    [property: Description("Highest maxAttempts a submission may ask for.")] int MaxMaxAttempts,
    [property: Description("Timeout of an attempt, in seconds, of a job whose submission gives none; null for none.")] int? DefaultTimeoutSeconds,
    [property: Description("Maximum size of a payload, as UTF-8 JSON, in bytes.")] int MaxPayloadBytes,
    [property: Description("Number of Online workers declaring the job type. Informational: a worker stopped without deregistering stays Online.")] int OnlineWorkers)
{
    public static JobTypeResponse From(JobTypeSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var definition = summary.Definition;
        return new(
            definition.Type.Value,
            definition.DefaultMaxAttempts,
            definition.MaxMaxAttempts,
            definition.DefaultTimeout is { } timeout ? (int)timeout.TotalSeconds : null,
            definition.MaxPayloadBytes,
            summary.OnlineWorkers);
    }
}
