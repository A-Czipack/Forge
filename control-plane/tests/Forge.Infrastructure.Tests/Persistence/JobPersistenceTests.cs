using System.Text.Json;
using Forge.Application;
using Forge.Domain;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>The <see cref="Job"/> aggregate stored and read through <see cref="IForgeDbContext"/>, as the use cases do.</summary>
public sealed class JobPersistenceTests(PostgresDatabase database)
{
    private const string ClientId = "client-1";

    private static readonly JobType _csvTransform = JobType.Parse("csv.transform");
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(30);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    /// <summary>
    /// Current time of the test, in UTC. Whole microseconds: the precision of PostgreSQL timestamps,
    /// so that a round trip returns the same value.
    /// </summary>
    private DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_job_round_trips_with_its_attempts_through_its_whole_lifecycle()
    {
        var job = NewJob(
            idempotencyKey: $"order-{Guid.NewGuid()}",
            timeout: TimeSpan.FromMinutes(10),
            labels: new Dictionary<string, string> { ["tenant"] = "billing", ["priority"] = "high" });
        await AddAsync(job);
        await AssertStoredAsync(job);

        job = await UpdateAsync(job.Id, loaded => loaded.Lease(PostgresDatabase.WorkerIds[0], _now, _leaseDuration));
        var firstLease = job.CurrentLease!.Id;
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.ExtendLease(firstLease, _now, _leaseDuration, 0.42f, "step 2"));
        Assert.NotNull(job.Progress);
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.Fail(
            firstLease,
            FailureKind.Retryable,
            new ExecutionError("Io", "Disk full."),
            _now,
            new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2),
            draw: 0.37));
        Assert.Equal(_now + TimeSpan.FromMilliseconds(4_740), job.AvailableAt);
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.Lease(PostgresDatabase.WorkerIds[1], _now, _leaseDuration));
        var secondLease = job.CurrentLease!.Id;
        Assert.Null(job.Progress);
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.ExtendLease(secondLease, _now, _leaseDuration, progressMessage: "rows read"));
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.Complete(secondLease, Json("""{ "output": "artifact://out", "rows": 42 }"""), _now));

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal((null, "rows read"), (job.Progress!.Value, job.Progress.Message));
        Assert.Collection(
            job.Attempts,
            first => Assert.Equal((1, AttemptOutcome.Retryable, "worker-a"), (first.Number, first.Outcome, first.WorkerId)),
            second => Assert.Equal((2, AttemptOutcome.Succeeded, "worker-b"), (second.Number, second.Outcome, second.WorkerId)));
    }

    [Fact]
    public async Task A_running_job_round_trips_with_its_lease_and_cancellation_request()
    {
        var job = NewJob();
        await AddAsync(job);

        job = await UpdateAsync(job.Id, loaded => loaded.Lease(PostgresDatabase.WorkerIds[1], _now, _leaseDuration));
        Advance();
        job = await UpdateAsync(job.Id, loaded => loaded.RequestCancel(_now));

        Assert.Equal(JobStatus.Running, job.Status);
        Assert.True(job.CancelRequested);
        Assert.Equal(PostgresDatabase.WorkerIds[1], job.CurrentLease!.WorkerId);
    }

    [Fact]
    public async Task A_retry_round_trips_with_its_link_which_the_deletion_of_the_failed_job_clears()
    {
        var original = NewJob();
        await AddAsync(original);
        original = await UpdateAsync(original.Id, loaded => loaded.Lease(PostgresDatabase.WorkerIds[0], _now, _leaseDuration));
        var leaseId = original.CurrentLease!.Id;
        original = await UpdateAsync(original.Id, loaded => loaded.Fail(
            leaseId,
            FailureKind.Fatal,
            new ExecutionError("input_read_failed", "No such artifact."),
            _now,
            new RetryPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2),
            draw: 0.5));
        Advance();
        var retry = NewJob(retryOf: original.Id);
        await AddAsync(retry);
        await AssertStoredAsync(retry);

        await using (var scope = database.CreateScope())
        {
            var found = await Db(scope).Jobs.Where(job => job.RetryOf == original.Id).Select(job => job.Id).ToListAsync(_cancellationToken);
            Assert.Equal([retry.Id], found);
            await Db(scope).Jobs.Where(job => job.Id == original.Id).ExecuteDeleteAsync(_cancellationToken);
        }

        await using (var scope = database.CreateScope())
        {
            var stored = await LoadAsync(Db(scope), retry.Id);
            Assert.Null(stored.RetryOf);
            Assert.Equal(JobStatus.Queued, stored.Status);
        }
    }

    [Fact]
    public async Task A_job_is_found_by_the_idempotency_key_of_its_client_only()
    {
        var key = $"order-{Guid.NewGuid()}";
        var job = NewJob(idempotencyKey: key);
        await AddAsync(job);
        await using var scope = database.CreateScope();
        var jobs = Db(scope).Jobs;

        var found = await jobs.SingleOrDefaultAsync(j => j.ClientId == ClientId && j.IdempotencyKey == key, _cancellationToken);

        Assert.Equal(job.Id, found?.Id);
        Assert.False(await jobs.AnyAsync(j => j.ClientId == "client-2" && j.IdempotencyKey == key, _cancellationToken));
    }

    [Fact]
    public async Task A_second_job_with_the_same_idempotency_key_of_a_client_is_refused()
    {
        var key = $"order-{Guid.NewGuid()}";
        await AddAsync(NewJob(idempotencyKey: key));

        await Assert.ThrowsAsync<DbUpdateException>(() => AddAsync(NewJob(idempotencyKey: key)));
        await AddAsync(NewJob(idempotencyKey: key, clientId: "client-2"));
    }

    [Fact]
    public async Task The_second_of_two_concurrent_saves_of_a_job_fails_with_a_concurrency_conflict()
    {
        var job = NewJob();
        await AddAsync(job);
        await using var firstScope = database.CreateScope();
        await using var secondScope = database.CreateScope();
        var first = await LoadAsync(Db(firstScope), job.Id);
        var second = await LoadAsync(Db(secondScope), job.Id);

        AssertApplied(first.RequestCancel(_now));
        await Db(firstScope).SaveChangesAsync(_cancellationToken);
        AssertApplied(second.Lease(PostgresDatabase.WorkerIds[0], _now, _leaseDuration));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Db(secondScope).SaveChangesAsync(_cancellationToken));
        await AssertStoredAsync(first);
    }

    private Job NewJob(
        string? idempotencyKey = null,
        string clientId = ClientId,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? labels = null,
        JobId? retryOf = null) =>
        Job.Submit(
            _csvTransform,
            Json("""{ "input": "artifact://in", "operations": [ { "op": "select" } ] }"""),
            3,
            timeout,
            labels,
            clientId,
            idempotencyKey,
            _now,
            retryOf);

    private void Advance() => _now += TimeSpan.FromSeconds(1);

    private async Task AddAsync(Job job)
    {
        await using var scope = database.CreateScope();
        var db = Db(scope);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(_cancellationToken);
    }

    /// <summary>Reads the job, applies a transition, saves it, and checks that a fresh read returns the same state.</summary>
    private async Task<Job> UpdateAsync(JobId id, Func<Job, TransitionResult> transition)
    {
        Job job;
        await using (var scope = database.CreateScope())
        {
            var db = Db(scope);
            job = await LoadAsync(db, id);
            AssertApplied(transition(job));
            await db.SaveChangesAsync(_cancellationToken);
        }

        await AssertStoredAsync(job);
        return job;
    }

    private Task<Job> LoadAsync(IForgeDbContext db, JobId id) => db.Jobs.SingleAsync(job => job.Id == id, _cancellationToken);

    private async Task AssertStoredAsync(Job expected)
    {
        await using var scope = database.CreateScope();
        var actual = await LoadAsync(Db(scope), expected.Id);

        Assert.Equal(expected.Type, actual.Type);
        Assert.True(JsonElement.DeepEquals(expected.Payload, actual.Payload), actual.Payload.GetRawText());
        Assert.Equal(expected.MaxAttempts, actual.MaxAttempts);
        Assert.Equal(expected.Timeout, actual.Timeout);
        Assert.Equal(expected.Labels, actual.Labels);
        Assert.Equal(expected.ClientId, actual.ClientId);
        Assert.Equal(expected.IdempotencyKey, actual.IdempotencyKey);
        Assert.Equal(expected.RetryOf, actual.RetryOf);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.AttemptCount, actual.AttemptCount);
        Assert.Equal(expected.Attempts.Select(attempt => attempt.ToString()), actual.Attempts.Select(attempt => attempt.ToString()));
        Assert.Equal(expected.CurrentLease, actual.CurrentLease);
        Assert.Equal(expected.CancelRequested, actual.CancelRequested);
        Assert.Equal(expected.Result.HasValue, actual.Result.HasValue);
        if (expected.Result is { } result)
        {
            Assert.True(JsonElement.DeepEquals(result, actual.Result!.Value), actual.Result.Value.GetRawText());
        }

        Assert.Equal(expected.LastError, actual.LastError);
        Assert.Equal(expected.Progress, actual.Progress);
        Assert.Equal(expected.CreatedAt, actual.CreatedAt);
        Assert.Equal(expected.AvailableAt, actual.AvailableAt);
        Assert.Equal(expected.StartedAt, actual.StartedAt);
        Assert.Equal(expected.FinishedAt, actual.FinishedAt);
    }

    private static IForgeDbContext Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<IForgeDbContext>();

    private static void AssertApplied(TransitionResult result) => Assert.True(result.IsSuccess, result.Error?.Message);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
