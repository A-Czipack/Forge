using Forge.Application.JobTypes;
using Microsoft.AspNetCore.Mvc;

namespace Forge.Api.JobTypes;

/// <summary>REST API of the job type catalogue, under <c>/api/v1/job-types</c>: read only (F014).</summary>
public static class JobTypeEndpoints
{
    public static IEndpointRouteBuilder MapJobTypeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var jobTypes = endpoints.MapGroup("/api/v1/job-types").WithTags("Job types");

        jobTypes.MapGet("/", ListAsync)
            .WithName("ListJobTypes")
            .WithSummary("List job types.")
            .WithDescription(
                "The job type catalogue, by type: the job types a submission may use, their defaults and bounds, "
                + "and the number of online workers declaring each. Job types declared by workers but missing from the catalogue "
                + "are not listed. Not paginated.");

        return endpoints;
    }

    private static async Task<JobTypeListResponse> ListAsync([FromServices] ListJobTypes listJobTypes, CancellationToken cancellationToken) =>
        JobTypeListResponse.From(await listJobTypes.ExecuteAsync(cancellationToken));
}
