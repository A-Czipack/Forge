using System.Text.Json;
using Forge.Application.Jobs;
using Forge.Application.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using FailureKind = Forge.Contracts.V1.FailureKind;
using Job = Forge.Domain.Jobs.Job;

namespace Forge.Api.Workers;

/// <summary>
/// gRPC service called by workers (<c>forge.v1.WorkerService</c>, docs/architecture/worker-protocol.md).
/// <c>RegisterWorker</c> and <c>DeregisterWorker</c> are served since F009 (<c>unknown_job_types</c> since F014), <c>LeaseJobs</c> since F010, <c>Heartbeat</c>,
/// <c>CompleteJob</c> and <c>FailJob</c> since F011, <c>DrainWorker</c> since F022.
/// </summary>
internal sealed partial class WorkerGrpcService(
    RegisterWorker registerWorker,
    DeregisterWorker deregisterWorker,
    DrainWorker drainWorker,
    LeaseJobs leaseJobs,
    Heartbeat heartbeat,
    CompleteJob completeJob,
    FailJob failJob,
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
                if (registered.UnknownJobTypes.Count > 0)
                {
                    LogUnknownJobTypes(worker.Id, registered.UnknownJobTypes);
                }

                var registration = new RegisterWorkerResponse
                {
                    LeaseDuration = Duration.FromTimeSpan(registered.LeaseDuration),
                    HeartbeatInterval = Duration.FromTimeSpan(registered.HeartbeatInterval),
                };
                registration.UnknownJobTypes.Add(registered.UnknownJobTypes.Select(type => type.Value));
                return registration;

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
    /// The worker drains before stopping (F022): <c>Draining</c>, it is leased no more jobs and its pending long poll ends
    /// without job; replaying the call succeeds. A worker never registered, or <c>Offline</c>, is <c>NOT_FOUND</c>.
    /// </summary>
    public override async Task<DrainWorkerResponse> DrainWorker(DrainWorkerRequest request, ServerCallContext context)
    {
        switch (await drainWorker.ExecuteAsync(request.WorkerId, context.CancellationToken))
        {
            case WorkerDraining draining:
                LogDraining(draining.Worker.Id);
                return new DrainWorkerResponse();

            case DrainWorkerNotFound notFound:
                throw new RpcException(new Status(
                    StatusCode.NotFound,
                    $"No online worker is registered with the id '{notFound.WorkerId}': register it again."));

            case DrainWorkerInvalid invalid:
                throw InvalidArgument("The drain is invalid", invalid.Errors);

            default:
                throw new InvalidOperationException("Unexpected drain result.");
        }
    }

    /// <summary>
    /// Long poll: up to <c>max_jobs</c> leased jobs, or none once <c>wait_timeout</c> (at most 20 s) elapsed, or at once for a
    /// draining worker (within the next rescan when it drains during the wait, F022). Cancelling the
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

    /// <summary>
    /// Extends the leases the worker still holds, lists the lost ones and, in <c>cancel_requested</c>, the extended ones
    /// whose job a client asked to cancel (F019).
    /// </summary>
    public override async Task<HeartbeatResponse> Heartbeat(HeartbeatRequest request, ServerCallContext context)
    {
        var command = new HeartbeatCommand(
            request.WorkerId,
            [.. request.Leases.Select(lease => new HeartbeatLease(
                lease.LeaseId,
                lease.HasProgress ? lease.Progress : null,
                lease.HasMessage ? lease.Message : null))]);
        switch (await heartbeat.ExecuteAsync(command, context.CancellationToken))
        {
            case HeartbeatRecorded recorded:
                if (recorded.Lost.Count > 0)
                {
                    LogLeasesLost(request.WorkerId, recorded.Lost);
                }

                var response = new HeartbeatResponse
                {
                    ExtendedUntil = recorded.ExtendedUntil is { } until ? Timestamp.FromDateTimeOffset(until) : null,
                };
                response.Lost.Add(recorded.Lost);
                response.CancelRequested.Add(recorded.CancelRequested);
                return response;

            case HeartbeatWorkerNotFound notFound:
                throw new RpcException(new Status(
                    StatusCode.NotFound,
                    $"No online worker is registered with the id '{notFound.WorkerId}': register it again."));

            case HeartbeatInvalid invalid:
                throw InvalidArgument("The heartbeat is invalid", invalid.Errors);

            default:
                throw new InvalidOperationException("Unexpected heartbeat result.");
        }
    }

    public override async Task<CompleteJobResponse> CompleteJob(CompleteJobRequest request, ServerCallContext context)
    {
        var command = new CompleteJobCommand(request.LeaseId, ToJson(request.Result));
        var outcome = Report(await completeJob.ExecuteAsync(command, context.CancellationToken), "completion");
        if (!outcome.Replayed)
        {
            LogCompleted(outcome.Job.Id, request.LeaseId);
        }

        return new CompleteJobResponse();
    }

    public override async Task<FailJobResponse> FailJob(FailJobRequest request, ServerCallContext context)
    {
        Domain.Jobs.FailureKind? kind = request.Kind switch
        {
            FailureKind.Retryable => Domain.Jobs.FailureKind.Retryable,
            FailureKind.Fatal => Domain.Jobs.FailureKind.Fatal,
            FailureKind.Cancelled => Domain.Jobs.FailureKind.Cancelled,
            _ => null,
        };
        var command = new FailJobCommand(request.LeaseId, kind, request.ErrorCode, request.ErrorMessage);
        var outcome = Report(await failJob.ExecuteAsync(command, context.CancellationToken), "failure");
        if (!outcome.Replayed)
        {
            LogFailed(outcome.Job.Id, request.LeaseId, kind!.Value, request.ErrorCode, outcome.Job.Status);
        }

        return new FailJobResponse();
    }

    /// <summary>The recorded outcome, or the gRPC error of a rejected one: fencing is <c>FAILED_PRECONDITION</c>.</summary>
    private static JobOutcomeRecorded Report(ReportJobOutcomeResult result, string what) => result switch
    {
        JobOutcomeRecorded recorded => recorded,
        JobLeaseRejected rejected => throw new RpcException(new Status(
            StatusCode.FailedPrecondition,
            $"The {what} is refused: {rejected.Reason} Abandon the result.")),
        JobOutcomeInvalid invalid => throw InvalidArgument($"The {what} is invalid", invalid.Errors),
        _ => throw new InvalidOperationException($"Unexpected {what} result."),
    };

    /// <summary>The result of a job as JSON; null when the worker sent none.</summary>
    private static JsonElement? ToJson(Struct? result)
    {
        if (result is null)
        {
            return null;
        }

        string json;
        try
        {
            json = JsonFormatter.Default.Format(result);
        }
        catch (InvalidOperationException)
        {
            // A value without kind (NaN and infinities are written as the strings "NaN", "Infinity", "-Infinity").
            throw InvalidArgument(
                "The completion is invalid",
                new Dictionary<string, string[]> { [Application.Jobs.CompleteJob.Fields.Result] = ["The result is not valid JSON."] });
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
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

            // Execution deadline of the attempt, when the job has a timeout: the lease never goes beyond it (F020).
            Deadline = job.Deadline is { } deadline ? Timestamp.FromDateTimeOffset(deadline) : null,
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Worker {WorkerId} declared job types missing from the catalogue: {JobTypes}. No job of these types is accepted.")]
    private partial void LogUnknownJobTypes(string workerId, IEnumerable<JobType> jobTypes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} deregistered.")]
    private partial void LogDeregistered(string workerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} draining: no more jobs are leased to it.")]
    private partial void LogDraining(string workerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Leased {Count} jobs to worker {WorkerId}.")]
    private partial void LogLeased(string workerId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} lost the leases {LeaseIds}.")]
    private partial void LogLeasesLost(string workerId, IEnumerable<string> leaseIds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} succeeded under the lease {LeaseId}.")]
    private partial void LogCompleted(JobId jobId, string leaseId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} failed under the lease {LeaseId} ({Kind} {ErrorCode}): now {Status}.")]
    private partial void LogFailed(JobId jobId, string leaseId, Domain.Jobs.FailureKind kind, string errorCode, JobStatus status);
}
