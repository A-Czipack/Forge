using Forge.Contracts.V1;

namespace Forge.Api.Workers;

/// <summary>
/// gRPC service called by workers (<c>forge.v1.WorkerService</c>). Every RPC answers
/// <c>UNIMPLEMENTED</c> (inherited behaviour) until features F009 to F011 implement them.
/// </summary>
internal sealed class WorkerGrpcService : WorkerService.WorkerServiceBase;
