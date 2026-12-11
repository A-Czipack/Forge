using System.Net;
using System.Text.Json;
using Forge.Api.Jobs;
using Forge.Api.Tests.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Forge.Api.Tests.Jobs.JobTestData;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Jobs;

/// <summary>
/// <c>POST /api/v1/jobs/{id}/cancel</c> (F019), against PostgreSQL, with a manual clock: a queued job is Cancelled at once,
/// a running one is flagged and its worker told by its heartbeat, then the outcome it reports ends the job.
/// </summary>
public sealed class CancelJobTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private static readonly TimeSpan _leaseDuration = WorkerProtocolHarness.LeaseDuration;

    private readonly WorkerProtocolHarness _harness = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    private WorkerTestClient Client => _harness.Client;

    private ManualClock Clock => _harness.Clock;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task Cancelling_a_queued_job_cancels_it_at_once_and_it_is_never_leased()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        var queued = await _harness.SubmitAsync(jobType);
        Clock.Advance(TimeSpan.FromSeconds(3));

        using var response = await CancelAsync(queued.Id.Value);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(new Uri($"/api/v1/jobs/{queued.Id}", UriKind.Relative), response.Headers.Location);
        var body = await ReadJsonAsync(response);
        Assert.Equal(["cancelRequested", "id", "status"], body.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(queued.Id.Value, body.GetProperty("id").GetGuid());
        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("cancelRequested").GetBoolean());

        var job = await GetJobAsync(queued.Id.Value);
        Assert.Equal("Cancelled", job.GetProperty("status").GetString());
        Assert.Equal(Clock.UtcNow, job.GetProperty("finishedAt").GetDateTimeOffset());
        Assert.Empty((await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
    }

    [Fact]
    public async Task Cancelling_a_job_queued_again_and_waiting_for_its_retry_delay_cancels_it()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        await Client.FailJobAsync(new FailJobRequest { LeaseId = leased.LeaseId, Kind = FailureKind.Retryable, ErrorCode = "Unavailable" });
        Assert.Equal(JobStatus.Queued, (await _harness.LoadJobAsync(leased.JobId)).Status);

        using var response = await CancelAsync(Guid.Parse(leased.JobId));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Cancelled", (await ReadJsonAsync(response)).GetProperty("status").GetString());
        Clock.Advance(WorkerProtocolHarness.FirstRetryDelay);
        Assert.Empty((await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(1, job.AttemptCount);
    }

    [Fact]
    public async Task Cancelling_a_running_job_flags_it_and_each_heartbeat_of_its_worker_returns_its_lease_while_extending_it()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        var otherWorkerId = await _harness.RegisterAsync(jobType);
        await _harness.SubmitAsync(jobType);
        await _harness.SubmitAsync(jobType);
        var cancelled = await _harness.LeaseAsync(workerId);
        var other = await _harness.LeaseAsync(otherWorkerId);

        using var response = await CancelAsync(Guid.Parse(cancelled.JobId));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await ReadJsonAsync(response);
        Assert.Equal("Running", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("cancelRequested").GetBoolean());
        Assert.True((await GetJobAsync(Guid.Parse(cancelled.JobId))).GetProperty("cancelRequested").GetBoolean());

        // Two heartbeats, the second past the initial expiry of the lease: the lease is returned and extended each time.
        Clock.Advance(TimeSpan.FromSeconds(20));
        var first = await Client.HeartbeatAsync(workerId, cancelled.LeaseId);
        var otherHeartbeat = await Client.HeartbeatAsync(otherWorkerId, other.LeaseId);
        Clock.Advance(TimeSpan.FromSeconds(20));
        var second = await Client.HeartbeatAsync(workerId, cancelled.LeaseId);

        Assert.Equal([cancelled.LeaseId], first.CancelRequested);
        Assert.Equal([cancelled.LeaseId], second.CancelRequested);
        Assert.Empty(first.Lost);
        Assert.Empty(second.Lost);
        Assert.Empty(otherHeartbeat.CancelRequested);
        var job = await _harness.LoadJobAsync(cancelled.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(Clock.UtcNow + _leaseDuration, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public async Task A_heartbeat_returns_the_cancelled_leases_in_the_order_of_the_request_and_never_a_lost_one()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        var otherWorkerId = await _harness.RegisterAsync(jobType);
        for (var i = 0; i < 4; i++)
        {
            await _harness.SubmitAsync(jobType);
        }

        var a = await _harness.LeaseAsync(workerId);
        var kept = await _harness.LeaseAsync(workerId);
        var b = await _harness.LeaseAsync(workerId);
        var foreign = await _harness.LeaseAsync(otherWorkerId);
        foreach (var leased in new[] { a, b, foreign })
        {
            using var response = await CancelAsync(Guid.Parse(leased.JobId));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        var heartbeat = await Client.HeartbeatAsync(workerId, b.LeaseId, foreign.LeaseId, kept.LeaseId, a.LeaseId);

        Assert.Equal([b.LeaseId, a.LeaseId], heartbeat.CancelRequested);
        Assert.Equal([foreign.LeaseId], heartbeat.Lost);
    }

    [Fact]
    public async Task A_worker_confirming_the_cancellation_ends_the_job_and_its_attempt_cancelled()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        using (var response = await CancelAsync(Guid.Parse(leased.JobId)))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.Equal([leased.LeaseId], (await Client.HeartbeatAsync(workerId, leased.LeaseId)).CancelRequested);
        Clock.Advance(TimeSpan.FromSeconds(1));
        await Client.FailJobAsync(new FailJobRequest
        {
            LeaseId = leased.LeaseId,
            Kind = FailureKind.Cancelled,
            ErrorCode = "cancelled",
            ErrorMessage = "Cancelled at line 2048.",
        });

        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(Clock.UtcNow, job.FinishedAt);
        Assert.Equal(AttemptOutcome.Cancelled, Assert.Single(job.Attempts).Outcome);
        Assert.Null(job.Result);
        Assert.Empty((await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
        Assert.Empty((await Client.HeartbeatAsync(workerId, leased.LeaseId)).CancelRequested);
    }

    public static TheoryData<FailureKind?, JobStatus, AttemptOutcome> OutcomesAfterTheRequest => new()
    {
        { null, JobStatus.Succeeded, AttemptOutcome.Succeeded },
        { FailureKind.Fatal, JobStatus.Failed, AttemptOutcome.Fatal },
        { FailureKind.Retryable, JobStatus.Cancelled, AttemptOutcome.Retryable },
    };

    [Theory]
    [MemberData(nameof(OutcomesAfterTheRequest))]
    public async Task Another_outcome_reported_after_the_request_ends_the_job_by_the_rules_of_the_domain(
        FailureKind? kind,
        JobStatus expectedStatus,
        AttemptOutcome expectedOutcome)
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        using (var response = await CancelAsync(Guid.Parse(leased.JobId)))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        if (kind is { } failure)
        {
            await Client.FailJobAsync(new FailJobRequest { LeaseId = leased.LeaseId, Kind = failure, ErrorCode = "Broken" });
        }
        else
        {
            var result = new Google.Protobuf.WellKnownTypes.Struct();
            result.Fields["rows"] = Google.Protobuf.WellKnownTypes.Value.ForNumber(42);
            await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId, Result = result });
        }

        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(expectedStatus, job.Status);
        Assert.Equal(expectedOutcome, Assert.Single(job.Attempts).Outcome);
        if (expectedStatus == JobStatus.Succeeded)
        {
            Assert.Equal(42, job.Result!.Value.GetProperty("rows").GetDouble());
        }

        Assert.Empty((await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
    }

    [Fact]
    public async Task When_the_worker_stops_after_the_request_its_expired_lease_ends_the_job_cancelled_without_new_attempt()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3);
        using var http = harness.CreateHttpClient();
        using (var response = await http.PostAsync(new Uri($"/api/v1/jobs/{leased.JobId}/cancel", UriKind.Relative), content: null, _cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        harness.Clock.Advance(_leaseDuration);
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(JobStatus.Cancelled, expired.Status);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(1, job.AttemptCount);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty((await harness.Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
    }

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Failed)]
    public async Task Cancelling_a_succeeded_or_failed_job_returns_409_with_its_status_and_leaves_it_unchanged(JobStatus status)
    {
        var (_, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 1);
        if (status == JobStatus.Succeeded)
        {
            await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId });
        }
        else
        {
            await Client.FailJobAsync(new FailJobRequest { LeaseId = leased.LeaseId, Kind = FailureKind.Fatal, ErrorCode = "Broken" });
        }

        var rowVersion = await _harness.RowVersionAsync(leased.JobId);

        using var response = await CancelAsync(Guid.Parse(leased.JobId));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal(status.ToString(), problem.GetProperty("currentStatus").GetString());
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(status, job.Status);
        Assert.False(job.CancelRequested);
        Assert.Equal(rowVersion, await _harness.RowVersionAsync(leased.JobId));
    }

    [Fact]
    public async Task Cancelling_a_cancelled_job_again_returns_202_and_leaves_it_unchanged()
    {
        var queued = await _harness.SubmitAsync(WorkerProtocolHarness.NewJobType());
        using (var first = await CancelAsync(queued.Id.Value))
        {
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        }

        var cancelled = await _harness.LoadJobAsync(queued.Id.ToString());
        var rowVersion = await _harness.RowVersionAsync(queued.Id.ToString());
        Clock.Advance(TimeSpan.FromMinutes(1));

        using var again = await CancelAsync(queued.Id.Value);

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var body = await ReadJsonAsync(again);
        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("cancelRequested").GetBoolean());
        Assert.Equal(rowVersion, await _harness.RowVersionAsync(queued.Id.ToString()));
        Assert.Equal(cancelled.FinishedAt, (await _harness.LoadJobAsync(queued.Id.ToString())).FinishedAt);
    }

    [Fact]
    public async Task Cancelling_a_running_job_again_returns_202_and_leaves_it_unchanged()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        using (var first = await CancelAsync(Guid.Parse(leased.JobId)))
        {
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        }

        var rowVersion = await _harness.RowVersionAsync(leased.JobId);

        using var again = await CancelAsync(Guid.Parse(leased.JobId));

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var body = await ReadJsonAsync(again);
        Assert.Equal("Running", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("cancelRequested").GetBoolean());
        Assert.Equal(rowVersion, await _harness.RowVersionAsync(leased.JobId));
    }

    [Fact]
    public async Task Cancellations_concurrent_with_heartbeats_all_succeed_and_flag_the_job_once()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        var rowVersion = await _harness.RowVersionAsync(leased.JobId);

        var cancellations = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await CancelAsync(Guid.Parse(leased.JobId));
            return response.StatusCode;
        });
        var heartbeats = Enumerable.Range(0, 8).Select(_ => Client.HeartbeatAsync(workerId, leased.LeaseId));
        var statuses = await Task.WhenAll(cancellations);
        await Task.WhenAll(heartbeats);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.Accepted, status));
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.True(job.CancelRequested);
        Assert.Equal([leased.LeaseId], (await Client.HeartbeatAsync(workerId, leased.LeaseId)).CancelRequested);
        Assert.True(await _harness.RowVersionAsync(leased.JobId) > rowVersion);
    }

    [Theory]
    [InlineData("3fa85f64-5717-4562-b3fc-2c963f66afa6")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public async Task Cancelling_an_unknown_job_is_404(string id)
    {
        using var client = _harness.CreateHttpClient();

        using var response = await client.PostAsync(new Uri($"/api/v1/jobs/{id}/cancel", UriKind.Relative), content: null, _cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_cancellation_is_logged_with_the_job_and_its_status()
    {
        var logs = new CapturedLogs();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            // The test hosts log from Warning only.
            builder.UseSetting($"Logging:LogLevel:{typeof(JobEndpoints).FullName}", "Information");
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs));
        });
        var queued = await _harness.SubmitAsync(WorkerProtocolHarness.NewJobType());
        using var client = host.CreateClient();

        using var response = await client.PostAsync(new Uri($"/api/v1/jobs/{queued.Id}/cancel", UriKind.Relative), content: null, _cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var log = Assert.Single(logs.Entries, entry => entry.Category == typeof(JobEndpoints).FullName && entry.Values.ContainsKey("Status"));
        Assert.Equal(LogLevel.Information, log.Level);
        Assert.Equal(queued.Id.Value, log.Values["JobId"]);
        Assert.Equal(JobStatus.Cancelled, log.Values["Status"]);
    }

    private async Task<HttpResponseMessage> CancelAsync(Guid id)
    {
        using var client = _harness.CreateHttpClient();
        return await client.PostAsync(new Uri($"/api/v1/jobs/{id}/cancel", UriKind.Relative), content: null, _cancellationToken);
    }

    private async Task<JsonElement> GetJobAsync(Guid id)
    {
        using var client = _harness.CreateHttpClient();
        using var response = await client.GetAsync(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        Json(await response.Content.ReadAsStringAsync(_cancellationToken));
}
