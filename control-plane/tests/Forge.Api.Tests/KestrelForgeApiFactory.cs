using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api on a real Kestrel server (loopback, plain HTTP, free port) on the database and artifact directory
/// of <see cref="ForgeApiDatabaseFactory"/>; its clients go through sockets. For the tests whose result depends on the
/// real transport: memory of a streamed body (the in-memory test server buffers request bodies), connections cut by the client.
/// </summary>
public sealed class KestrelForgeApiFactory : WebApplicationFactory<Program>
{
    private readonly ForgeApiDatabaseFactory _database;

    public KestrelForgeApiFactory(ForgeApiDatabaseFactory database)
    {
        _database = database;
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
        builder.UseSetting("Kestrel:Endpoints:Https:Url", "http://127.0.0.1:0");
        builder.UseSetting("Kestrel:Endpoints:Https:Protocols", "Http1");
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
    }
}
