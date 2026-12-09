using Forge.Contracts.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Forge.Api.Tests;

public sealed class WorkerGrpcServiceTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    // Forge.Api only generates the server side of the contract: the call is described by hand.
    private static readonly Method<RegisterWorkerRequest, RegisterWorkerResponse> _registerWorker = new(
        MethodType.Unary,
        WorkerService.Descriptor.FullName,
        "RegisterWorker",
        Marshaller(RegisterWorkerRequest.Parser),
        Marshaller(RegisterWorkerResponse.Parser));

    [Fact]
    public async Task RegisterWorker_is_served_and_answers_unimplemented()
    {
        using var channel = GrpcChannel.ForAddress(
            factory.Server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = factory.Server.CreateHandler() });
        var request = new RegisterWorkerRequest { WorkerId = "test-worker", JobTypes = { "csv.transform" }, MaxConcurrency = 1 };

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await channel.CreateCallInvoker().AsyncUnaryCall(
                _registerWorker,
                host: null,
                new CallOptions(cancellationToken: TestContext.Current.CancellationToken),
                request));

        Assert.Equal(StatusCode.Unimplemented, exception.StatusCode);
    }

    private static Marshaller<T> Marshaller<T>(MessageParser<T> parser)
        where T : IMessage<T> =>
        Marshallers.Create(message => message.ToByteArray(), parser.ParseFrom);
}
