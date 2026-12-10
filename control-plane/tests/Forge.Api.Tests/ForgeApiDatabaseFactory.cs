using Forge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Forge.Api.Tests.ForgeApiDatabaseFactory))]

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api in memory on a PostgreSQL container (Testcontainers, needs Docker), migrated once,
/// shared by the whole test assembly: each test works on its own jobs (own idempotency keys, own job types).
/// </summary>
public sealed class ForgeApiDatabaseFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await Services.MigrateForgeDatabaseAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _container.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Forge", ConnectionString);

        // Keep the test output readable: no log of every SQL command.
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
    }
}
