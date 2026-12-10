using Forge.Application.Jobs;
using Forge.Application.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Job = Forge.Domain.Jobs.Job;

namespace Forge.Api.Workers;

/// <summary>
/// gRPC service called by workers (<c>forge.v1.WorkerService</c>, docs/architecture/worker-protocol.md).
/// <c>RegisterWorker</c> and <c>DeregisterWorker</c> are served since F009, <c>LeaseJobs</c> since F010; the other RPCs
/// answer <c>UNIMPLEMENTED</c> (inherited behaviour) until F011.
/// </summary>
internal sealed partial class WorkerGrpcService(
    RegisterWorker registerWorker,
    DeregisterWorker deregisterWorker,
    LeaseJobs leaseJobs,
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

    /// <summary>
    /// Long poll: up to <c>max_jobs</c> leased jobs, or none once <c>wait_timeout</c> (at most 20 s) elapsed. Cancelling the
    /// call (deadline) ends the wait; jobs leased just before are then recovered when their lease expires (F016).
    /// </summary>
    public override async Task<LeaseJobsResponse> LeaseJobs(LeaseJobsRequest request, ServerCallContext context)
    {
        var command = new LeaseJobsCommand(request.WorkerId, request.MaxJobs, ToTimeSpan(request.WaitTimeout));
        switch (await leaseJobs.ExecuteAsync(command, context.CancellationToken))
        {
            case JobsLeased leased:
                if (leased.Jobs.Count > 0)
                {
                    LogLeased(request.WorkerId, leased.Jobs.Count);
                }

                var response = new LeaseJobsResponse();
                response.Jobs.Add(leased.Jobs.Select(ToLeasedJob));
                return response;

            case LeaseWorkerNotFound notFound:
                throw new RpcException(new Status(
                    StatusCode.NotFound,
                    $"No online worker is registered with the id '{notFound.WorkerId}': register it again."));

            case LeaseJobsInvalid invalid:
                throw InvalidArgument("The lease request is invalid", invalid.Errors);

            default:
                throw new InvalidOperationException("Unexpected lease result.");
        }
    }

    private static TimeSpan? ToTimeSpan(Duration? duration)
    {
        if (duration is null)
        {
            return null;
        }

        try
        {
            return duration.ToTimeSpan();
        }
        catch (InvalidOperationException)
        {
            // Seconds and nanoseconds out of range or of opposite signs.
            throw InvalidArgument(
                "The lease request is invalid",
                new Dictionary<string, string[]> { [Application.Jobs.LeaseJobs.Fields.WaitTimeout] = ["The duration is not valid."] });
        }
    }

    private static LeasedJob ToLeasedJob(Job job)
    {
        var lease = job.CurrentLease ?? throw new InvalidOperationException($"The leased job {job.Id} has no lease.");
        var attempt = job.Attempts[^1];
        return new LeasedJob
        {
            JobId = job.Id.ToString(),
            JobType = job.Type.Value,
            LeaseId = lease.Id.ToString(),
            Attempt = (uint)attempt.Number,
            LeaseExpiresAt = Timestamp.FromDateTimeOffset(lease.ExpiresAt),

            // Execution deadline of the attempt, when the job has a timeout (enforced by F020).
            Deadline = job.Timeout is { } timeout ? Timestamp.FromDateTimeOffset(attempt.StartedAt + timeout) : null,
            Payload = Struct.Parser.ParseJson(job.Payload.GetRawText()),

            // trace_context stays empty until the trace context is stored with the job (F024).
        };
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "Leased {Count} jobs to worker {WorkerId}.")]
    private partial void LogLeased(string workerId, int count);
}
