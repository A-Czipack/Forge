using Forge.Application;
using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>The artifact metadata stored and read through <see cref="IForgeDbContext"/>, as the use cases do.</summary>
public sealed class ArtifactPersistenceTests(PostgresDatabase database)
{
    private const string Sha256 = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_artifact_round_trips_with_its_metadata()
    {
        var artifact = Artifact.Create(ArtifactId.New(_now), "ab/key", 5_000_000_000, Sha256, "text/csv; charset=utf-8", "orders.csv", null, _now);
        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            db.Artifacts.Add(artifact);
            await db.SaveChangesAsync(_cancellationToken);
        }

        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            var loaded = await db.Artifacts.AsNoTracking().SingleAsync(a => a.Id == artifact.Id, _cancellationToken);

            Assert.Equivalent(artifact, loaded, strict: true);
            Assert.Null(await ProducedByJobIdAsync(scope, artifact.Id));
        }
    }

    [Fact]
    public async Task An_artifact_round_trips_with_the_job_that_produced_it()
    {
        var job = Job.Submit(JobType.Parse("csv.transform"), System.Text.Json.JsonDocument.Parse("{}").RootElement, 1, null, null, "client-1", null, _now);
        var artifact = Artifact.Create(ArtifactId.New(_now), "ef/key", 1, Sha256, "text/csv", "output.csv", job.Id, _now);
        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            db.Jobs.Add(job);
            db.Artifacts.Add(artifact);
            await db.SaveChangesAsync(_cancellationToken);
        }

        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
            var loaded = await db.Artifacts.AsNoTracking().SingleAsync(a => a.Id == artifact.Id, _cancellationToken);

            Assert.Equal(job.Id, loaded.ProducedByJobId);
            Assert.Equal(job.Id.Value, await ProducedByJobIdAsync(scope, artifact.Id));
        }
    }

    [Fact]
    public async Task The_purge_of_the_producing_job_keeps_the_artifact()
    {
        var job = Job.Submit(JobType.Parse("csv.transform"), System.Text.Json.JsonDocument.Parse("{}").RootElement, 1, null, null, "client-1", null, _now);
        var artifact = Artifact.Create(ArtifactId.New(_now), "cd/key", 1, Sha256, "text/csv", null, job.Id, _now);
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        db.Jobs.Add(job);
        db.Artifacts.Add(artifact);
        await db.SaveChangesAsync(_cancellationToken);
        Assert.Equal(job.Id.Value, await ProducedByJobIdAsync(scope, artifact.Id));

        await db.Database.ExecuteSqlAsync($"DELETE FROM jobs WHERE id = {job.Id.Value}", _cancellationToken);

        Assert.Null(await ProducedByJobIdAsync(scope, artifact.Id));
    }

    [Fact]
    public async Task The_database_refuses_an_invalid_sha256()
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO artifacts (id, storage_key, size_bytes, sha256, content_type, created_at)
            VALUES ({Guid.CreateVersion7()}, 'ef/key', 1, 'NOT-A-SHA', 'text/csv', now())
            """,
            _cancellationToken));
    }

    private async Task<Guid?> ProducedByJobIdAsync(AsyncServiceScope scope, ArtifactId id) =>
        await scope.ServiceProvider.GetRequiredService<ForgeDbContext>().Database
            .SqlQuery<Guid?>($"SELECT produced_by_job_id AS \"Value\" FROM artifacts WHERE id = {id.Value}")
            .SingleAsync(_cancellationToken);
}
