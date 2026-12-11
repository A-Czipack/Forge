using System.Net;
using System.Text.Json;
using Forge.Application.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Grpc.Core;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;

namespace Forge.Api.Tests.Workers;

/// <summary>Passes of the worker liveness tracker (<see cref="MarkSilentWorkersOffline"/>, F016) on a database of their own, with a manual clock.</summary>
public sealed class WorkerLivenessTests(ForgeApiDatabaseFactory factory)
{
    private static readonly TimeSpan _offlineAfter = WorkerSettings.DefaultOfflineAfter;

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_worker_silent_for_longer_than_OfflineAfter_goes_offline_and_must_register_again()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var silent = await harness.RegisterAsync(TestJobTypes.Listed);
        await harness.SubmitAsync(TestJobTypes.Listed);
        var leased = await harness.LeaseAsync(silent);
        var alive = await harness.RegisterAsync(TestJobTypes.Listed);
        Assert.Equal(2, await OnlineWorkersAsync(harness));

        // The silent worker's last sign of life is exactly OfflineAfter old: not offline yet.
        harness.Clock.Advance(TimeSpan.FromSeconds(20));
        await harness.Client.HeartbeatAsync(alive);
        harness.Clock.Advance(_offlineAfter - TimeSpan.FromSeconds(20));
        Assert.Empty(await harness.MarkSilentWorkersOfflineAsync());

        harness.Clock.Advance(TimeSpan.FromMicroseconds(1));
        Assert.Equal([silent], await harness.MarkSilentWorkersOfflineAsync());
        Assert.Empty(await harness.MarkSilentWorkersOfflineAsync());

        Assert.Equal(WorkerStatus.Offline, (await harness.LoadWorkerAsync(silent)).Status);
        Assert.Equal(WorkerStatus.Online, (await harness.LoadWorkerAsync(alive)).Status);
        Assert.Equal(1, await OnlineWorkersAsync(harness));

        // Informational: its job keeps its lease, which expires on its own.
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(silent, job.CurrentLease!.WorkerId);

        // Told it is unknown, it registers again and is counted again.
        var heartbeat = await Assert.ThrowsAsync<RpcException>(() => harness.Client.HeartbeatAsync(silent, leased.LeaseId));
        Assert.Equal(StatusCode.NotFound, heartbeat.StatusCode);
        var lease = await Assert.ThrowsAsync<RpcException>(() =>
            harness.Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = silent, MaxJobs = 1 }));
        Assert.Equal(StatusCode.NotFound, lease.StatusCode);

        await harness.Client.RegisterWorkerAsync(Request(silent, [TestJobTypes.Listed]));
        Assert.Equal(WorkerStatus.Online, (await harness.LoadWorkerAsync(silent)).Status);
        Assert.Equal(2, await OnlineWorkersAsync(harness));
    }

    [Fact]
    public async Task A_deregistered_worker_is_left_as_it_is()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var stopped = await harness.RegisterAsync(TestJobTypes.Listed);
        await harness.Client.DeregisterWorkerAsync(stopped);

        harness.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Empty(await harness.MarkSilentWorkersOfflineAsync());
        Assert.Equal(WorkerStatus.Offline, (await harness.LoadWorkerAsync(stopped)).Status);
    }

    private async Task<int> OnlineWorkersAsync(WorkerProtocolHarness harness)
    {
        using var http = harness.CreateHttpClient();
        using var response = await http.GetAsync(new Uri("/api/v1/job-types", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_cancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == TestJobTypes.Listed)
            .GetProperty("onlineWorkers").GetInt32();
    }
}
