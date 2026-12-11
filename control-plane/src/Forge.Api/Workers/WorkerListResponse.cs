using System.ComponentModel;
using Forge.Domain.Workers;

namespace Forge.Api.Workers;

/// <summary>The workers returned by <c>GET /api/v1/workers</c>.</summary>
public sealed record WorkerListResponse(
    [property: Description("Every registered worker, Offline ones included, by id.")] IReadOnlyList<WorkerResponse> Items)
{
    public static WorkerListResponse From(IEnumerable<Worker> workers)
    {
        ArgumentNullException.ThrowIfNull(workers);
        return new([.. workers.Select(WorkerResponse.From)]);
    }
}

/// <summary>A registered worker, as it declared itself at its latest registration.</summary>
public sealed record WorkerResponse(
    [property: Description("Stable worker id, chosen by the worker.")] string Id,
    [property: Description("Job types the worker can execute (its capabilities), e.g. 'csv.transform'.")] IReadOnlyList<string> JobTypes,
    [property: Description("Maximum number of jobs the worker executes concurrently.")] int MaxConcurrency,
    [property: Description("Version of the worker binary, as declared; may be empty.")] string Version,
    [property: Description("Key/value pairs declared by the worker (zone, os…); null when it declared none.")] IReadOnlyDictionary<string, string>? Labels,
    [property: Description("Status of the worker. Informational: the leases decide who executes a job.")] WorkerStatus Status,
    [property: Description("Time of the latest registration (latest start of the worker), UTC.")] DateTimeOffset RegisteredAt,
    [property: Description("Latest sign of life of the worker (registration or heartbeat), UTC.")] DateTimeOffset LastHeartbeatAt)
{
    public static WorkerResponse From(Worker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        return new(
            worker.Id,
            [.. worker.JobTypes.Select(type => type.Value)],
            worker.MaxConcurrency,
            worker.Version,
            worker.Labels,
            worker.Status,
            worker.RegisteredAt,
            worker.LastHeartbeatAt);
    }
}
