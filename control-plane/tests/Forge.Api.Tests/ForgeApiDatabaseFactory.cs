using Forge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Forge.Api.Tests.ForgeApiDatabaseFactory))]

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api in memory on a PostgreSQL container (Testcontainers, needs Docker), migrated once,
/// shared by the whole test assembly: each test works on its own jobs (own idempotency keys, own job types).
/// Artifacts are stored in a temporary directory of the assembly, deleted at the end.
/// </summary>
public sealed class ForgeApiDatabaseFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();

    public string ConnectionString => _container.GetConnectionString();

    /// <summary>Root of the artifact store (<c>Artifacts:RootPath</c>).</summary>
    public string ArtifactsRoot { get; } = Path.Combine(Path.GetTempPath(), "forge-api-tests", Guid.NewGuid().ToString("N"));

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await Services.MigrateForgeDatabaseAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _container.DisposeAsync();
        if (Directory.Exists(ArtifactsRoot))
        {
            Directory.Delete(ArtifactsRoot, recursive: true);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Forge", ConnectionString);
        builder.UseSetting("Artifacts:RootPath", ArtifactsRoot);
        TestJobTypes.Configure(builder);
        builder.ConfigureTestServices(TestBackgroundTasks.Remove);

        // Keep the test output readable: no log of every SQL command.
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
    }
}
