using System.Text.Json;
using Forge.Application;
using Forge.Domain;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests.Jobs;

/// <summary>Jobs written straight to the database of <see cref="ForgeApiDatabaseFactory"/>, in any status, through the domain.</summary>
internal sealed class JobTestData(ForgeApiDatabaseFactory factory)
{
    public const string WorkerId = "worker-api-tests";

    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    /// <summary>A job type of its own, so that a test lists only its jobs.</summary>
    public static string NewJobType() => $"t{Guid.NewGuid():N}.list";

    /// <summary>Now, at the microsecond (PostgreSQL's precision), so that a job reads back as it was saved.</summary>
    public static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks % 10));
    }

    public static Job NewJob(string? type = null, DateTimeOffset? createdAt = null, int maxAttempts = 3, IReadOnlyDictionary<string, string>? labels = null) =>
        Job.Submit(
            JobType.Parse(type ?? NewJobType()),
            Json("""{ "input": "artifact://in" }"""),
            maxAttempts,
            TimeSpan.FromSeconds(600),
            labels,
            ClientIds.Anonymous,
            idempotencyKey: null,
            createdAt ?? Now());

    public static void Apply(TransitionResult result) =>
        Assert.True(result.IsSuccess && !result.IsReplay, result.Error?.Message);

    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Saves the jobs, after registering the worker their attempts refer to.</summary>
    public async Task SaveAsync(params IEnumerable<Job> jobs)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO workers (id, job_types, max_concurrency, version, status, registered_at, last_heartbeat_at)
            VALUES ({WorkerId}, ARRAY['csv.transform'], 4, '1.0.0', 'Online', now(), now())
            ON CONFLICT (id) DO NOTHING
            """,
            TestContext.Current.CancellationToken);
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
