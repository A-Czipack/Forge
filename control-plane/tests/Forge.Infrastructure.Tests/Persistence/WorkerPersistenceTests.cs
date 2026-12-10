using Forge.Application;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>The workers stored and read through <see cref="IForgeDbContext"/>, as the use cases do. Each test has its own worker ids.</summary>
public sealed class WorkerPersistenceTests(PostgresDatabase database)
{
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
    private static readonly JobType _csv = JobType.Parse("csv.transform");
    private static readonly JobType _sql = JobType.Parse("sql.query");

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_worker_round_trips_with_its_declaration()
    {
        var worker = Worker.Register(NewId(), [_sql, _csv], 4, "1.2.0", new Dictionary<string, string> { ["zone"] = "eu-west", ["os"] = "linux" }, _now);
        await SaveAsync(db => db.Workers.Add(worker));

        var loaded = await LoadAsync(worker.Id);

        Assert.Equivalent(worker, loaded, strict: true);
        Assert.Equal([_sql, _csv], loaded.JobTypes);
    }

    [Fact]
    public async Task A_worker_without_labels_reads_back_without_labels()
    {
        var worker = Worker.Register(NewId(), [_csv], 1, "", labels: null, _now);
        await SaveAsync(db => db.Workers.Add(worker));

        var loaded = await LoadAsync(worker.Id);

        Assert.Null(loaded.Labels);
        Assert.Equal(string.Empty, loaded.Version);
    }

    [Fact]
    public async Task A_new_registration_and_a_deregistration_are_saved()
    {
        var worker = Worker.Register(NewId(), [_csv], 4, "1.0.0", new Dictionary<string, string> { ["zone"] = "a" }, _now);
        await SaveAsync(db => db.Workers.Add(worker));
        var later = _now.AddMinutes(5);

        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            var tracked = await db.Workers.SingleAsync(w => w.Id == worker.Id, _cancellationToken);
            tracked.Reregister([_sql, _csv], 8, "2.0.0", new Dictionary<string, string> { ["zone"] = "b" }, later);
            await db.SaveChangesAsync(_cancellationToken);
        }

        var reregistered = await LoadAsync(worker.Id);
        Assert.Equal([_sql, _csv], reregistered.JobTypes);
        Assert.Equal(8, reregistered.MaxConcurrency);
        Assert.Equal("2.0.0", reregistered.Version);
        Assert.Equal("b", reregistered.Labels!["zone"]);
        Assert.Equal(later, reregistered.RegisteredAt);
        Assert.Equal(later, reregistered.LastHeartbeatAt);

        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            (await db.Workers.SingleAsync(w => w.Id == worker.Id, _cancellationToken)).Deregister();
            await db.SaveChangesAsync(_cancellationToken);
        }

        Assert.Equal(WorkerStatus.Offline, (await LoadAsync(worker.Id)).Status);
    }

    [Fact]
    public async Task The_job_types_are_stored_as_a_text_array()
    {
        var worker = Worker.Register(NewId(), [_csv, _sql], 1, "", null, _now);
        await SaveAsync(db => db.Workers.Add(worker));

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(_cancellationToken);
        await using var command = new NpgsqlCommand("SELECT job_types FROM workers WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", worker.Id);

        Assert.Equal(["csv.transform", "sql.query"], (string[])(await command.ExecuteScalarAsync(_cancellationToken))!);
    }

    [Theory]
    [InlineData(new string[0], 1, "ck_workers_job_types")]
    [InlineData(new[] { "csv.transform" }, 0, "ck_workers_max_concurrency")]
    public async Task The_database_refuses_a_worker_without_job_types_or_concurrency(string[] jobTypes, int maxConcurrency, string constraint)
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();

        var exception = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO workers (id, job_types, max_concurrency, version, status, registered_at, last_heartbeat_at)
            VALUES ({NewId()}, {jobTypes}, {maxConcurrency}, '', 'Online', now(), now())
            """,
            _cancellationToken));

        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        Assert.Equal(constraint, exception.ConstraintName);
    }

    private static string NewId() => $"worker-{Guid.NewGuid():N}";

    private async Task SaveAsync(Action<IForgeDbContext> change)
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        change(db);
        await db.SaveChangesAsync(_cancellationToken);
    }

    private async Task<Worker> LoadAsync(string id)
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        return await db.Workers.AsNoTracking().SingleAsync(w => w.Id == id, _cancellationToken);
    }
}
