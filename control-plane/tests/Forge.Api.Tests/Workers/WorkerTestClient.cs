using Forge.Contracts.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// gRPC client of <c>forge.v1.WorkerService</c> on an in-memory Forge.Api. Forge.Api only generates the server side
/// of the contract, so the calls are described here from the generated messages.
/// </summary>
internal sealed class WorkerTestClient : IDisposable
{
    private static readonly Method<RegisterWorkerRequest, RegisterWorkerResponse> _registerWorker =
        Unary("RegisterWorker", RegisterWorkerRequest.Parser, RegisterWorkerResponse.Parser);

    private static readonly Method<DeregisterWorkerRequest, DeregisterWorkerResponse> _deregisterWorker =
        Unary("DeregisterWorker", DeregisterWorkerRequest.Parser, DeregisterWorkerResponse.Parser);

    private static readonly Method<DrainWorkerRequest, DrainWorkerResponse> _drainWorker =
        Unary("DrainWorker", DrainWorkerRequest.Parser, DrainWorkerResponse.Parser);

    private static readonly Method<LeaseJobsRequest, LeaseJobsResponse> _leaseJobs =
        Unary("LeaseJobs", LeaseJobsRequest.Parser, LeaseJobsResponse.Parser);

    private static readonly Method<HeartbeatRequest, HeartbeatResponse> _heartbeat =
        Unary("Heartbeat", HeartbeatRequest.Parser, HeartbeatResponse.Parser);

    private static readonly Method<CompleteJobRequest, CompleteJobResponse> _completeJob =
        Unary("CompleteJob", CompleteJobRequest.Parser, CompleteJobResponse.Parser);

    private static readonly Method<FailJobRequest, FailJobResponse> _failJob =
        Unary("FailJob", FailJobRequest.Parser, FailJobResponse.Parser);

    private readonly GrpcChannel _channel;
    private readonly CallInvoker _invoker;

    public WorkerTestClient(WebApplicationFactory<Program> factory)
        : this(GrpcChannel.ForAddress(factory.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() }))
    {
    }

    /// <summary>A client of a real server (<see cref="KestrelForgeApiFactory"/> on HTTP/2), through sockets.</summary>
    public WorkerTestClient(Uri address)
        : this(GrpcChannel.ForAddress(address))
    {
    }

    private WorkerTestClient(GrpcChannel channel)
    {
        _channel = channel;
        _invoker = _channel.CreateCallInvoker();
    }

    public Task<RegisterWorkerResponse> RegisterWorkerAsync(RegisterWorkerRequest request) => CallAsync(_registerWorker, request);

    public Task<DeregisterWorkerResponse> DeregisterWorkerAsync(string workerId) =>
        CallAsync(_deregisterWorker, new DeregisterWorkerRequest { WorkerId = workerId });

    public Task<DrainWorkerResponse> DrainWorkerAsync(string workerId) =>
        CallAsync(_drainWorker, new DrainWorkerRequest { WorkerId = workerId });

    /// <summary>Calls <c>LeaseJobs</c>; with a <paramref name="deadline"/> (UTC), the call is cancelled by the client once it passes.</summary>
    public Task<LeaseJobsResponse> LeaseJobsAsync(LeaseJobsRequest request, DateTime? deadline = null) => CallAsync(_leaseJobs, request, deadline);

    public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request) => CallAsync(_heartbeat, request);

    /// <summary>Calls <c>Heartbeat</c> for these leases of the worker.</summary>
    public Task<HeartbeatResponse> HeartbeatAsync(string workerId, params string[] leaseIds)
    {
        var request = new HeartbeatRequest { WorkerId = workerId };
        request.Leases.Add(leaseIds.Select(leaseId => new LeaseProgress { LeaseId = leaseId }));
        return HeartbeatAsync(request);
    }

    public Task<CompleteJobResponse> CompleteJobAsync(CompleteJobRequest request) => CallAsync(_completeJob, request);

    public Task<FailJobResponse> FailJobAsync(FailJobRequest request) => CallAsync(_failJob, request);

    public void Dispose() => _channel.Dispose();

    private async Task<TResponse> CallAsync<TRequest, TResponse>(Method<TRequest, TResponse> method, TRequest request, DateTime? deadline = null)
        where TRequest : class
        where TResponse : class =>
        await _invoker.AsyncUnaryCall(
            method,
            host: null,
            new CallOptions(deadline: deadline, cancellationToken: TestContext.Current.CancellationToken),
            request);

    private static Method<TRequest, TResponse> Unary<TRequest, TResponse>(string name, MessageParser<TRequest> request, MessageParser<TResponse> response)
        where TRequest : IMessage<TRequest>
        where TResponse : IMessage<TResponse> =>
        new(MethodType.Unary, WorkerService.Descriptor.FullName, name, Marshaller(request), Marshaller(response));

    private static Marshaller<T> Marshaller<T>(MessageParser<T> parser)
        where T : IMessage<T> =>
        Marshallers.Create(message => message.ToByteArray(), parser.ParseFrom);
}
