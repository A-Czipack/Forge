using Forge.Application.Workers;
using Microsoft.AspNetCore.Mvc;

namespace Forge.Api.Workers;

/// <summary>REST API of the workers, under <c>/api/v1/workers</c>: read only, for diagnosis (F009).</summary>
public static class WorkerEndpoints
{
    public static IEndpointRouteBuilder MapWorkerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var workers = endpoints.MapGroup("/api/v1/workers").WithTags("Workers");

        workers.MapGet("/", ListAsync)
            .WithName("ListWorkers")
            .WithSummary("List workers.")
            .WithDescription(
                "Every worker registered through the worker protocol, Offline ones included, by id: "
                + "its capabilities, its status and its latest sign of life. Not paginated.");

        return endpoints;
    }

    private static async Task<WorkerListResponse> ListAsync([FromServices] ListWorkers listWorkers, CancellationToken cancellationToken) =>
        WorkerListResponse.From(await listWorkers.ExecuteAsync(cancellationToken));
}
