using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Forge.Api.Tests.Jobs;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// <c>LeaseJobs</c> (F010) through a .NET gRPC client, against PostgreSQL. Each test leases jobs of its own types,
/// to workers of its own ids, so that the tests running at the same time do not see each other's jobs.
/// </summary>
public sealed class LeaseJobsTests(ForgeApiDatabaseFactory factory) : IDisposable
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(30);

    private readonly WorkerTestClient _client = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Ten_workers_in_parallel_lease_each_of_1000_jobs_exactly_once_and_only_of_their_types()
    {
        string common = NewJobType(), extra = NewJobType(), undeclared = NewJobType();
        await SaveJobsAsync(Enumerable.Range(0, 1000).Select(i => NewJob(common, i)));
        await SaveJobsAsync(Enumerable.Range(0, 200).Select(i => NewJob(extra, i)));
        await SaveJobsAsync(Enumerable.Range(0, 100).Select(i => NewJob(undeclared, i)));

        // Five workers declare the common type only, five also the extra type; none declares the third one.
        var workers = Enumerable.Range(0, 10)
            .Select(i => (Id: NewWorkerId(), Types: i < 5 ? new[] { common } : [common, extra]))
            .ToArray();
        foreach (var (id, types) in workers)
        {
            await _client.RegisterWorkerAsync(Request(id, types, maxConcurrency: 10));
        }

        var received = new ConcurrentBag<(string WorkerId, LeasedJob Job)>();
        await Task.WhenAll(workers.Select(worker => Task.Run(
            async () =>
            {
                // Lease until the queue looks empty to this worker: jobs locked by the others are skipped, never shared.
                while (true)
                {
                    var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = worker.Id, MaxJobs = 7 });
                    if (response.Jobs.Count == 0)
                    {
                        return;
                    }

                    foreach (var job in response.Jobs)
                    {
                        received.Add((worker.Id, job));
                    }
                }
            },
            _cancellationToken)));

        // Each job is leased exactly once.
        Assert.Equal(1200, received.Count);
        Assert.Equal(1200, received.Select(r => r.Job.JobId).Distinct().Count());
        Assert.Equal(1000, received.Count(r => r.Job.JobType == common));
        Assert.Equal(200, received.Count(r => r.Job.JobType == extra));

        // Never a job of a type the worker did not declare.
        var typesById = workers.ToDictionary(w => w.Id, w => w.Types);
        Assert.All(received, r => Assert.Contains(r.Job.JobType, typesById[r.WorkerId]));

        // In storage: one running attempt per leased job, under the lease and for the worker that received it.
        var stored = await LoadJobsAsync(common, extra);
        Assert.Equal(1200, stored.Count);
        var byId = received.ToDictionary(r => r.Job.JobId);
        Assert.All(stored, job =>
        {
            Assert.Equal(JobStatus.Running, job.Status);
            var attempt = Assert.Single(job.Attempts);
            var (workerId, leased) = byId[job.Id.ToString()];
            Assert.Equal(workerId, attempt.WorkerId);
            Assert.Equal(leased.LeaseId, attempt.LeaseId.ToString());
            Assert.Equal(AttemptOutcome.Running, attempt.Outcome);
        });

        // The jobs of the undeclared type are still waiting.
        Assert.All(await LoadJobsAsync(undeclared), job =>
        {
            Assert.Equal(JobStatus.Queued, job.Status);
            Assert.Empty(job.Attempts);
        });
    }

    [Fact]
    public async Task A_leased_job_carries_its_lease_attempt_deadline_and_payload()
    {
        var type = NewJobType();
        var payload = """{ "input": "artifact://in", "operations": [{ "op": "select", "columns": ["id"] }], "limit": 3, "strict": true, "note": null }""";
        var job = Job.Submit(
            JobType.Parse(type),
            JobTestData.Json(payload),
            maxAttempts: 3,
            TimeSpan.FromSeconds(600),
            labels: null,
            "anonymous",
            idempotencyKey: null,
            JobTestData.Now().AddMinutes(-1));
        await SaveJobsAsync([job]);
        var workerId = await RegisterAsync(type);

        var before = JobTestData.Now();
        var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });

        var leased = Assert.Single(response.Jobs);
        var stored = Assert.Single(await LoadJobsAsync(type));
        var attempt = Assert.Single(stored.Attempts);
        Assert.Equal(job.Id.ToString(), leased.JobId);
        Assert.Equal(type, leased.JobType);
        Assert.Equal(attempt.LeaseId.ToString(), leased.LeaseId);
        Assert.Equal(1u, leased.Attempt);
        Assert.InRange(attempt.StartedAt, before, JobTestData.Now());
        Assert.Equal(attempt.StartedAt, stored.StartedAt);
        Assert.Equal(Timestamp.FromDateTimeOffset(attempt.StartedAt + _leaseDuration), leased.LeaseExpiresAt);
        Assert.Equal(stored.CurrentLease!.ExpiresAt, leased.LeaseExpiresAt.ToDateTimeOffset());
        Assert.Equal(Timestamp.FromDateTimeOffset(attempt.StartedAt + TimeSpan.FromSeconds(600)), leased.Deadline);
        Assert.Equal(Struct.Parser.ParseJson(payload), leased.Payload);
        Assert.Empty(leased.TraceContext);
    }

    [Fact]
    public async Task A_job_without_timeout_has_no_deadline()
    {
        var type = NewJobType();
        await SaveJobsAsync([Job.Submit(JobType.Parse(type), JobTestData.Json("{}"), 1, null, null, "anonymous", null, JobTestData.Now().AddMinutes(-1))]);
        var workerId = await RegisterAsync(type);

        var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });

        Assert.Null(Assert.Single(response.Jobs).Deadline);
    }

    [Fact]
    public async Task Jobs_are_leased_oldest_first_and_no_more_than_the_worker_concurrency()
    {
        var type = NewJobType();
        var jobs = Enumerable.Range(0, 3).Select(i => NewJob(type, i)).ToArray();
        await SaveJobsAsync(jobs.Reverse());
        var workerId = await RegisterAsync(type, maxConcurrency: 2);

        var first = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 5 });
        var second = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 5 });

        Assert.Equal([jobs[0].Id.ToString(), jobs[1].Id.ToString()], first.Jobs.Select(job => job.JobId));
        Assert.Equal([jobs[2].Id.ToString()], second.Jobs.Select(job => job.JobId));
    }

    [Fact]
    public async Task A_job_not_available_yet_is_not_leased()
    {
        var type = NewJobType();
        await SaveJobsAsync([Job.Submit(JobType.Parse(type), JobTestData.Json("{}"), 1, null, null, "anonymous", null, JobTestData.Now().AddHours(1))]);
        var workerId = await RegisterAsync(type);

        var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });

        Assert.Empty(response.Jobs);
        Assert.Equal(JobStatus.Queued, Assert.Single(await LoadJobsAsync(type)).Status);
    }

    [Fact]
    public async Task Without_wait_timeout_an_empty_queue_answers_at_once()
    {
        var workerId = await RegisterAsync(NewJobType());

        var stopwatch = Stopwatch.StartNew();
        var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });

        Assert.Empty(response.Jobs);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Answered after {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task A_long_poll_without_job_answers_empty_once_its_wait_timeout_elapsed()
    {
        var workerId = await RegisterAsync(NewJobType());

        var stopwatch = Stopwatch.StartNew();
        var response = await _client.LeaseJobsAsync(LongPoll(workerId, TimeSpan.FromMilliseconds(1500)));

        Assert.Empty(response.Jobs);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(1400), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task A_job_submitted_during_a_long_poll_is_leased_to_the_waiting_worker_in_less_than_500_ms()
    {
        // A type of the catalogue, submitted by no other test.
        var type = TestJobTypes.LeaseWakeUp;
        var workerId = await RegisterAsync(type);
        using var http = factory.CreateClient();

        // Several rounds: the periodic rescan (every second) alone would rarely be fast enough each time.
        for (var round = 0; round < 3; round++)
        {
            var poll = _client.LeaseJobsAsync(LongPoll(workerId, TimeSpan.FromSeconds(15)));
            await Task.Delay(TimeSpan.FromMilliseconds(700), _cancellationToken);
            Assert.False(poll.IsCompleted);

            var stopwatch = Stopwatch.StartNew();
            using var submitted = await http.PostAsJsonAsync("/api/v1/jobs", new { type, payload = new { round } }, _cancellationToken);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            var response = await poll;
            stopwatch.Stop();

            Assert.Equal(type, Assert.Single(response.Jobs).JobType);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500), $"Round {round}: leased {stopwatch.Elapsed} after the submission.");
        }
    }

    [Fact]
    public async Task Cancelling_waiting_calls_ends_their_wait_at_once_and_one_connection_listens_for_all()
    {
        // On a real server: the in-memory test server turns the stream reset at the deadline into an error of the call.
        await using var server = new KestrelForgeApiFactory(factory, protocols: "Http2");
        using var client = new WorkerTestClient(server.Address);
        var type = NewJobType();
        var workerIds = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var id = NewWorkerId();
            await client.RegisterWorkerAsync(Request(id, [type]));
            workerIds.Add(id);
        }

        var listener = server.Services.GetRequiredService<JobNotificationListener>();
        var sessionsBefore = await CountListeningSessionsAsync();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        var stopwatch = Stopwatch.StartNew();
        var polls = workerIds.Select(id => client.LeaseJobsAsync(LongPoll(id, TimeSpan.FromSeconds(20)), deadline)).ToArray();

        // Five waiting calls, one listening connection for the whole server.
        await Task.Delay(TimeSpan.FromSeconds(1), _cancellationToken);
        Assert.Equal(5, listener.WatchCount);
        Assert.Equal(sessionsBefore + 1, await CountListeningSessionsAsync());

        foreach (var poll in polls)
        {
            var exception = await Assert.ThrowsAsync<RpcException>(() => poll);
            Assert.Equal(StatusCode.DeadlineExceeded, exception.StatusCode);
        }

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3.5), $"The calls ended after {stopwatch.Elapsed}.");

        // On the server too, the waits ended: their watches are gone.
        var waitedFor = Stopwatch.StartNew();
        while (listener.WatchCount > 0 && waitedFor.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), _cancellationToken);
        }

        Assert.Equal(0, listener.WatchCount);
    }

    [Fact]
    public async Task An_unknown_worker_is_not_found()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = NewWorkerId(), MaxJobs = 1 }));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task A_deregistered_worker_is_not_found_and_leases_again_once_registered_again()
    {
        var type = NewJobType();
        await SaveJobsAsync([NewJob(type, 0)]);
        var workerId = await RegisterAsync(type);
        await _client.DeregisterWorkerAsync(workerId);

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 }));
        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
        Assert.Equal(JobStatus.Queued, Assert.Single(await LoadJobsAsync(type)).Status);

        await _client.RegisterWorkerAsync(Request(workerId, [type]));
        var response = await _client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });
        Assert.Single(response.Jobs);
    }

    [Fact]
    public async Task An_invalid_request_lists_every_invalid_field()
    {
        var request = new LeaseJobsRequest { WorkerId = " ", MaxJobs = 0, WaitTimeout = Duration.FromTimeSpan(TimeSpan.FromSeconds(-1)) };

        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.LeaseJobsAsync(request));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("worker_id: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("max_jobs: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("wait_timeout: ", exception.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_malformed_wait_timeout_is_invalid()
    {
        var workerId = await RegisterAsync(NewJobType());
        var request = new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1, WaitTimeout = new Duration { Seconds = 1, Nanos = -1 } };

        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.LeaseJobsAsync(request));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("wait_timeout: ", exception.Status.Detail, StringComparison.Ordinal);
    }

    private static string NewJobType() => $"t{Guid.NewGuid():N}.lease";

    /// <summary>A job available since a minute ago, plus <paramref name="rank"/> milliseconds: lower ranks are older.</summary>
    private static Job NewJob(string type, int rank) =>
        Job.Submit(
            JobType.Parse(type),
            JobTestData.Json($$"""{ "rank": {{rank}} }"""),
            maxAttempts: 3,
            timeout: null,
            labels: null,
            "anonymous",
            idempotencyKey: null,
            JobTestData.Now().AddMinutes(-1).AddMilliseconds(rank));

    private static LeaseJobsRequest LongPoll(string workerId, TimeSpan wait) =>
        new() { WorkerId = workerId, MaxJobs = 1, WaitTimeout = Duration.FromTimeSpan(wait) };

    private async Task<string> RegisterAsync(string type, uint maxConcurrency = 2)
    {
        var workerId = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(workerId, [type], maxConcurrency));
        return workerId;
    }

    private async Task SaveJobsAsync(IEnumerable<Job> jobs)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync(_cancellationToken);
    }

    private async Task<List<Job>> LoadJobsAsync(params string[] types)
    {
        var jobTypes = types.Select(JobType.Parse).ToList();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Jobs.AsNoTracking().Where(job => jobTypes.Contains(job.Type)).ToListAsync(_cancellationToken);
    }

    /// <summary>Sessions of the database listening to the job notifications, that is of the listener of the instance.</summary>
    private async Task<long> CountListeningSessionsAsync()
    {
        await using var connection = new NpgsqlConnection(factory.ConnectionString);
        await connection.OpenAsync(_cancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = @name", connection);
        command.Parameters.AddWithValue("name", JobNotificationListener.ApplicationName);
        return (long)(await command.ExecuteScalarAsync(_cancellationToken))!;
    }
}
