using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Forge.Infrastructure.Tests.Persistence.PostgresDatabase))]

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>
/// One PostgreSQL container (Testcontainers, needs Docker) for the whole test assembly, migrated once.
/// Tests share it: each one works on its own jobs, and on the workers seeded here.
/// </summary>
public sealed class PostgresDatabase : IAsyncLifetime
{
    public static readonly string[] WorkerIds = ["worker-a", "worker-b"];

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();
    private ServiceProvider? _services;

    public string ConnectionString => _container.GetConnectionString();

    /// <summary>Application services wired as in Forge.Api; resolve scoped services from <see cref="CreateScope"/>.</summary>
    public IServiceProvider Services => _services ?? throw new InvalidOperationException("The database is not started.");

    public AsyncServiceScope CreateScope() => Services.CreateAsyncScope();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _services = new ServiceCollection().AddForgePersistence(ConnectionString).BuildServiceProvider();
        await _services.MigrateForgeDatabaseAsync();

        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        foreach (var workerId in WorkerIds)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO workers (id, job_types, max_concurrency, version, status, registered_at, last_heartbeat_at)
                VALUES ({workerId}, ARRAY['csv.transform'], 4, '1.0.0', 'Online', now(), now())
                """);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}
