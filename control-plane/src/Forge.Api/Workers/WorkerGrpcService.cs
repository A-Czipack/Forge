using Forge.Application.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;

namespace Forge.Api.Workers;

/// <summary>
/// gRPC service called by workers (<c>forge.v1.WorkerService</c>, docs/architecture/worker-protocol.md).
/// <c>RegisterWorker</c> and <c>DeregisterWorker</c> are served since F009; the other RPCs answer
/// <c>UNIMPLEMENTED</c> (inherited behaviour) until F010 and F011.
/// </summary>
internal sealed partial class WorkerGrpcService(
    RegisterWorker registerWorker,
    DeregisterWorker deregisterWorker,
    ILogger<WorkerGrpcService> logger) : WorkerService.WorkerServiceBase
{
    public override async Task<RegisterWorkerResponse> RegisterWorker(RegisterWorkerRequest request, ServerCallContext context)
    {
        var command = new RegisterWorkerCommand(
            request.WorkerId,
            [.. request.JobTypes],
            request.MaxConcurrency,
            request.Version,
            request.Labels.ToDictionary(label => label.Key, label => (string?)label.Value, StringComparer.Ordinal));

        switch (await registerWorker.ExecuteAsync(command, context.CancellationToken))
        {
            case WorkerRegistered registered:
                var worker = registered.Worker;
                LogRegistered(worker.Id, worker.JobTypes, worker.MaxConcurrency, worker.Version);
                return new RegisterWorkerResponse
                {
                    LeaseDuration = Duration.FromTimeSpan(registered.LeaseDuration),
                    HeartbeatInterval = Duration.FromTimeSpan(registered.HeartbeatInterval),
                };

            case WorkerRegistrationInvalid invalid:
                throw InvalidArgument("The worker registration is invalid", invalid.Errors);

            default:
                throw new InvalidOperationException("Unexpected registration result.");
        }
    }

    public override async Task<DeregisterWorkerResponse> DeregisterWorker(DeregisterWorkerRequest request, ServerCallContext context)
    {
        switch (await deregisterWorker.ExecuteAsync(request.WorkerId, context.CancellationToken))
        {
            case WorkerDeregistered deregistered:
                LogDeregistered(deregistered.Worker.Id);
                return new DeregisterWorkerResponse();

            case WorkerNotFound notFound:
                throw new RpcException(new Status(StatusCode.NotFound, $"No worker is registered with the id '{notFound.WorkerId}'."));

            case WorkerDeregistrationInvalid invalid:
                throw InvalidArgument("The worker deregistration is invalid", invalid.Errors);

            default:
                throw new InvalidOperationException("Unexpected deregistration result.");
        }
    }

    /// <summary><c>INVALID_ARGUMENT</c> whose detail lists the messages by field: "summary: field: message; field: message".</summary>
    private static RpcException InvalidArgument(string summary, IReadOnlyDictionary<string, string[]> errors) =>
        new(new Status(
            StatusCode.InvalidArgument,
            $"{summary}: {string.Join("; ", errors.SelectMany(error => error.Value.Select(message => $"{error.Key}: {message}")))}"));

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} registered: job types {JobTypes}, max concurrency {MaxConcurrency}, version '{Version}'.")]
    private partial void LogRegistered(string workerId, IEnumerable<JobType> jobTypes, int maxConcurrency, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} deregistered.")]
    private partial void LogDeregistered(string workerId);
}
