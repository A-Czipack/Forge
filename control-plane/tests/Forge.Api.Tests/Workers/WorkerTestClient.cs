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

    private static readonly Method<LeaseJobsRequest, LeaseJobsResponse> _leaseJobs =
        Unary("LeaseJobs", LeaseJobsRequest.Parser, LeaseJobsResponse.Parser);

    private readonly GrpcChannel _channel;
    private readonly CallInvoker _invoker;

    public WorkerTestClient(WebApplicationFactory<Program> factory)
    {
        _channel = GrpcChannel.ForAddress(
            factory.Server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() });
        _invoker = _channel.CreateCallInvoker();
    }

    public Task<RegisterWorkerResponse> RegisterWorkerAsync(RegisterWorkerRequest request) => CallAsync(_registerWorker, request);

    public Task<DeregisterWorkerResponse> DeregisterWorkerAsync(string workerId) =>
        CallAsync(_deregisterWorker, new DeregisterWorkerRequest { WorkerId = workerId });

    public Task<LeaseJobsResponse> LeaseJobsAsync(LeaseJobsRequest request) => CallAsync(_leaseJobs, request);

    public void Dispose() => _channel.Dispose();

    private async Task<TResponse> CallAsync<TRequest, TResponse>(Method<TRequest, TResponse> method, TRequest request)
        where TRequest : class
        where TResponse : class =>
        await _invoker.AsyncUnaryCall(method, host: null, new CallOptions(cancellationToken: TestContext.Current.CancellationToken), request);

    private static Method<TRequest, TResponse> Unary<TRequest, TResponse>(string name, MessageParser<TRequest> request, MessageParser<TResponse> response)
        where TRequest : IMessage<TRequest>
        where TResponse : IMessage<TResponse> =>
        new(MethodType.Unary, WorkerService.Descriptor.FullName, name, Marshaller(request), Marshaller(response));

    private static Marshaller<T> Marshaller<T>(MessageParser<T> parser)
        where T : IMessage<T> =>
        Marshallers.Create(message => message.ToByteArray(), parser.ParseFrom);
}
