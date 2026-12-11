using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// <c>DrainWorker</c> (F022) through a .NET gRPC client, against PostgreSQL: a draining worker is leased no more jobs,
/// its pending long poll ends without job, and it finishes the jobs it holds. Each test uses its own job types and workers.
/// </summary>
public sealed class DrainWorkerTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private readonly WorkerProtocolHarness _harness = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    private WorkerTestClient Client => _harness.Client;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task A_draining_worker_is_listed_draining_and_draining_again_succeeds()
    {
        var workerId = await _harness.RegisterAsync(WorkerProtocolHarness.NewJobType());

        await Client.DrainWorkerAsync(workerId);
        Assert.Equal(WorkerStatus.Draining, (await _harness.LoadWorkerAsync(workerId)).Status);
        Assert.Equal("Draining", await ListedStatusAsync(workerId));

        await Client.DrainWorkerAsync(workerId);
        Assert.Equal(WorkerStatus.Draining, (await _harness.LoadWorkerAsync(workerId)).Status);
    }

    [Fact]
    public async Task An_unknown_or_offline_worker_is_not_found_and_an_invalid_id_is_invalid()
    {
        var unknown = await Assert.ThrowsAsync<RpcException>(() => Client.DrainWorkerAsync(NewWorkerId()));
        Assert.Equal(StatusCode.NotFound, unknown.StatusCode);

        var offline = await _harness.RegisterAsync(WorkerProtocolHarness.NewJobType());
        await Client.DeregisterWorkerAsync(offline);
        var deregistered = await Assert.ThrowsAsync<RpcException>(() => Client.DrainWorkerAsync(offline));
        Assert.Equal(StatusCode.NotFound, deregistered.StatusCode);
        Assert.Equal(WorkerStatus.Offline, (await _harness.LoadWorkerAsync(offline)).Status);

        var invalid = await Assert.ThrowsAsync<RpcException>(() => Client.DrainWorkerAsync(" "));
        Assert.Equal(StatusCode.InvalidArgument, invalid.StatusCode);
        Assert.Contains("worker_id: ", invalid.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_draining_worker_is_leased_nothing_at_once_and_an_online_worker_of_its_type_gets_the_job()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var draining = await _harness.RegisterAsync(jobType);
        await Client.DrainWorkerAsync(draining);
        var job = await _harness.SubmitAsync(jobType);

        var stopwatch = Stopwatch.StartNew();
        var response = await Client.LeaseJobsAsync(LongPoll(draining, TimeSpan.FromSeconds(10)));
        Assert.Empty(response.Jobs);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Answered after {stopwatch.Elapsed}.");
        Assert.Equal(JobStatus.Queued, (await _harness.LoadJobAsync(job.Id.ToString())).Status);

        var online = await _harness.RegisterAsync(jobType);
        var leased = await _harness.LeaseAsync(online);
        Assert.Equal(job.Id.ToString(), leased.JobId);
    }

    [Fact]
    public async Task A_long_poll_ends_without_job_within_a_rescan_once_another_instance_drains_the_worker()
    {
        // Another instance of the Control Plane, on the same database, with its own job notification listener.
        await using var other = factory.WithWebHostBuilder(_ => { });
        using var otherClient = new WorkerTestClient(other);
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);

        var poll = Client.LeaseJobsAsync(LongPoll(workerId, TimeSpan.FromSeconds(15)));
        await Task.Delay(TimeSpan.FromMilliseconds(700), _cancellationToken);
        Assert.False(poll.IsCompleted);

        var stopwatch = Stopwatch.StartNew();
        await otherClient.DrainWorkerAsync(workerId);
        var response = await poll;
        stopwatch.Stop();

        Assert.Empty(response.Jobs);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1.5), $"The long poll ended {stopwatch.Elapsed} after the drain.");
    }

    [Fact]
    public async Task A_draining_worker_extends_completes_and_fails_the_jobs_it_holds()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        await _harness.SubmitAsync(jobType);
        await _harness.SubmitAsync(jobType);
        var response = await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 2 });
        Assert.Equal(2, response.Jobs.Count);
        var (completed, failed) = (response.Jobs[0], response.Jobs[1]);

        await Client.DrainWorkerAsync(workerId);
        _harness.Clock.Advance(TimeSpan.FromSeconds(10));
        var heartbeat = await Client.HeartbeatAsync(workerId, completed.LeaseId, failed.LeaseId);
        Assert.Empty(heartbeat.Lost);
        Assert.Equal(Timestamp.FromDateTimeOffset(_harness.Clock.UtcNow + WorkerProtocolHarness.LeaseDuration), heartbeat.ExtendedUntil);

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = completed.LeaseId });
        await Client.FailJobAsync(new FailJobRequest
        {
            LeaseId = failed.LeaseId,
            Kind = FailureKind.Retryable,
            ErrorCode = "worker_shutdown",
            ErrorMessage = "The worker stopped before the end of the attempt.",
        });

        Assert.Equal(JobStatus.Succeeded, (await _harness.LoadJobAsync(completed.JobId)).Status);
        var retried = await _harness.LoadJobAsync(failed.JobId);
        Assert.Equal(JobStatus.Queued, retried.Status);
        Assert.Equal(_harness.Clock.UtcNow + WorkerProtocolHarness.FirstRetryDelay, retried.AvailableAt);
        Assert.Equal("worker_shutdown", Assert.Single(retried.Attempts).Error!.Code);
        Assert.Equal(WorkerStatus.Draining, (await _harness.LoadWorkerAsync(workerId)).Status);
    }

    [Fact]
    public async Task A_draining_worker_goes_offline_when_it_deregisters()
    {
        var workerId = await _harness.RegisterAsync(WorkerProtocolHarness.NewJobType());
        await Client.DrainWorkerAsync(workerId);

        await Client.DeregisterWorkerAsync(workerId);

        Assert.Equal(WorkerStatus.Offline, (await _harness.LoadWorkerAsync(workerId)).Status);
    }

    [Fact]
    public async Task A_draining_worker_restarted_with_the_same_id_is_online_and_leases_again()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        await Client.DrainWorkerAsync(workerId);
        var job = await _harness.SubmitAsync(jobType);

        await Client.RegisterWorkerAsync(Request(workerId, [jobType], maxConcurrency: 10));

        Assert.Equal(WorkerStatus.Online, (await _harness.LoadWorkerAsync(workerId)).Status);
        Assert.Equal(job.Id.ToString(), (await _harness.LeaseAsync(workerId)).JobId);
    }

    private static LeaseJobsRequest LongPoll(string workerId, TimeSpan wait) =>
        new() { WorkerId = workerId, MaxJobs = 1, WaitTimeout = Duration.FromTimeSpan(wait) };

    /// <summary>Status of the worker in <c>GET /api/v1/workers</c>.</summary>
    private async Task<string?> ListedStatusAsync(string workerId)
    {
        using var http = _harness.CreateHttpClient();
        using var response = await http.GetAsync(new Uri("/api/v1/workers", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_cancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == workerId)
            .GetProperty("status").GetString();
    }
}
