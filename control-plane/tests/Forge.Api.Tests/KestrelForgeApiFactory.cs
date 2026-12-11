using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api on a real Kestrel server (loopback, plain HTTP, free port) on the database and artifact directory
/// of <see cref="ForgeApiDatabaseFactory"/>; its clients go through sockets. For the tests whose result depends on the
/// real transport: memory of a streamed body (the in-memory test server buffers request bodies), connections cut by the client,
/// gRPC deadlines (the in-memory test server turns the stream reset at the deadline into an error of the call).
/// </summary>
public sealed class KestrelForgeApiFactory : WebApplicationFactory<Program>
{
    private readonly ForgeApiDatabaseFactory _database;
    private readonly string _protocols;

    /// <param name="database">Database and artifact directory to use.</param>
    /// <param name="protocols">Kestrel protocols: <c>Http1</c>, or <c>Http2</c> for gRPC (plain HTTP/2, without TLS).</param>
    public KestrelForgeApiFactory(ForgeApiDatabaseFactory database, string protocols = "Http1")
    {
        _database = database;
        _protocols = protocols;
        UseKestrel();
        StartServer();
        var server = Services.GetRequiredService<IServer>();
        Address = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    /// <summary>Address the server listens on.</summary>
    public Uri Address { get; }

    /// <summary>A client of the server through sockets (<see cref="SocketsHttpHandler"/>), which streams request and response bodies.</summary>
    public HttpClient CreateSocketClient() =>
        new(new SocketsHttpHandler()) { BaseAddress = Address, Timeout = TimeSpan.FromMinutes(5) };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Forge", _database.ConnectionString);
        builder.UseSetting("Artifacts:RootPath", _database.ArtifactsRoot);
        TestJobTypes.Configure(builder);
        builder.ConfigureTestServices(TestBackgroundTasks.Remove);
        builder.UseSetting("Kestrel:Endpoints:Https:Url", "http://127.0.0.1:0");
        builder.UseSetting("Kestrel:Endpoints:Https:Protocols", _protocols);
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
    }
}
