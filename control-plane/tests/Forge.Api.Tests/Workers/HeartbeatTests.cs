using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;

namespace Forge.Api.Tests.Workers;

/// <summary><c>Heartbeat</c> (F011) through a .NET gRPC client, against PostgreSQL, with a manual clock.</summary>
public sealed class HeartbeatTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private static readonly TimeSpan _leaseDuration = WorkerProtocolHarness.LeaseDuration;

    private readonly WorkerProtocolHarness _harness = new(factory);

    private WorkerTestClient Client => _harness.Client;

    private ManualClock Clock => _harness.Clock;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task A_lease_extended_by_heartbeats_stays_valid_beyond_its_initial_duration()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        await _harness.SubmitAsync(jobType);
        await _harness.SubmitAsync(jobType);
        var kept = await _harness.LeaseAsync(workerId);
        var neglected = await _harness.LeaseAsync(workerId);
        var leasedAt = Clock.UtcNow;
        Assert.Equal(Timestamp.FromDateTimeOffset(leasedAt + _leaseDuration), kept.LeaseExpiresAt);

        // Two heartbeats for one lease only, the second past the initial expiry of both leases.
        Clock.Advance(TimeSpan.FromSeconds(20));
        var first = await Client.HeartbeatAsync(workerId, kept.LeaseId);
        Clock.Advance(TimeSpan.FromSeconds(20));
        var second = await Client.HeartbeatAsync(workerId, kept.LeaseId);

        Assert.Equal(Timestamp.FromDateTimeOffset(leasedAt + TimeSpan.FromSeconds(20) + _leaseDuration), first.ExtendedUntil);
        Assert.Equal(Timestamp.FromDateTimeOffset(leasedAt + TimeSpan.FromSeconds(40) + _leaseDuration), second.ExtendedUntil);
        Assert.Empty(first.Lost);
        Assert.Empty(second.Lost);
        Assert.Empty(second.CancelRequested);

        var job = await _harness.LoadJobAsync(kept.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(second.ExtendedUntil.ToDateTimeOffset(), job.CurrentLease!.ExpiresAt);
        Assert.Equal(leasedAt + TimeSpan.FromSeconds(40), (await _harness.LoadWorkerAsync(workerId)).LastHeartbeatAt);

        // 45 s after the lease: the extended lease is still valid, the other one expired with its initial duration.
        Clock.Advance(TimeSpan.FromSeconds(5));
        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = kept.LeaseId });
        var expired = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = neglected.LeaseId }));

        Assert.Equal(StatusCode.FailedPrecondition, expired.StatusCode);
        Assert.Equal(JobStatus.Succeeded, (await _harness.LoadJobAsync(kept.JobId)).Status);
        Assert.Equal(JobStatus.Running, (await _harness.LoadJobAsync(neglected.JobId)).Status);
    }

    [Fact]
    public async Task Malformed_unknown_expired_finished_and_foreign_leases_are_lost_and_never_extended()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        var otherWorkerId = await _harness.RegisterAsync(jobType);
        for (var i = 0; i < 4; i++)
        {
            await _harness.SubmitAsync(jobType);
        }

        var held = await _harness.LeaseAsync(workerId);
        var finished = await _harness.LeaseAsync(workerId);
        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = finished.LeaseId });

        // 31 s later: a lease expired, the held one kept alive by a heartbeat, a valid one of another worker.
        var expiring = await _harness.LeaseAsync(workerId);
        Clock.Advance(TimeSpan.FromSeconds(20));
        await Client.HeartbeatAsync(workerId, held.LeaseId);
        var foreign = await _harness.LeaseAsync(otherWorkerId);
        Clock.Advance(TimeSpan.FromSeconds(11));

        var unknown = Guid.CreateVersion7().ToString();
        var response = await Client.HeartbeatAsync(
            workerId, held.LeaseId, "not-a-lease", unknown, expiring.LeaseId, finished.LeaseId, foreign.LeaseId, unknown, held.LeaseId.ToUpperInvariant());

        Assert.Equal(Timestamp.FromDateTimeOffset(Clock.UtcNow + _leaseDuration), response.ExtendedUntil);
        Assert.Equal(["not-a-lease", unknown, expiring.LeaseId, finished.LeaseId, foreign.LeaseId], response.Lost);
        Assert.Equal(Clock.UtcNow + _leaseDuration, (await _harness.LoadJobAsync(held.JobId)).CurrentLease!.ExpiresAt);
        Assert.Equal(foreign.LeaseExpiresAt.ToDateTimeOffset(), (await _harness.LoadJobAsync(foreign.JobId)).CurrentLease!.ExpiresAt);
        Assert.Equal(expiring.LeaseExpiresAt.ToDateTimeOffset(), (await _harness.LoadJobAsync(expiring.JobId)).CurrentLease!.ExpiresAt);
        Assert.Null((await _harness.LoadJobAsync(finished.JobId)).CurrentLease);
    }

    [Fact]
    public async Task A_heartbeat_extending_no_lease_has_no_expiry_and_still_records_the_sign_of_life()
    {
        var workerId = await _harness.RegisterAsync(WorkerProtocolHarness.NewJobType());
        Clock.Advance(TimeSpan.FromSeconds(10));

        var empty = await Client.HeartbeatAsync(workerId);
        var onlyLost = await Client.HeartbeatAsync(workerId, Guid.CreateVersion7().ToString());

        Assert.Null(empty.ExtendedUntil);
        Assert.Empty(empty.Lost);
        Assert.Empty(empty.CancelRequested);
        Assert.Null(onlyLost.ExtendedUntil);
        Assert.Single(onlyLost.Lost);
        Assert.Equal(Clock.UtcNow, (await _harness.LoadWorkerAsync(workerId)).LastHeartbeatAt);
    }

    [Fact]
    public async Task An_unknown_or_offline_worker_is_not_found_and_its_leases_are_not_extended()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        await Client.DeregisterWorkerAsync(workerId);
        Clock.Advance(TimeSpan.FromSeconds(10));

        var offline = await Assert.ThrowsAsync<RpcException>(() => Client.HeartbeatAsync(workerId, leased.LeaseId));
        var unknown = await Assert.ThrowsAsync<RpcException>(() => Client.HeartbeatAsync(NewWorkerId(), leased.LeaseId));

        Assert.Equal(StatusCode.NotFound, offline.StatusCode);
        Assert.Equal(StatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(leased.LeaseExpiresAt.ToDateTimeOffset(), (await _harness.LoadJobAsync(leased.JobId)).CurrentLease!.ExpiresAt);
        var worker = await _harness.LoadWorkerAsync(workerId);
        Assert.Equal(worker.RegisteredAt, worker.LastHeartbeatAt);
    }

    [Fact]
    public async Task Heartbeats_concurrent_with_the_completion_of_their_jobs_all_succeed()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        for (var i = 0; i < 20; i++)
        {
            await _harness.SubmitAsync(jobType);
        }

        var leases = new List<LeasedJob>();
        for (var i = 0; i < 2; i++)
        {
            leases.AddRange((await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 10 })).Jobs);
        }

        string[] leaseIds = [.. leases.Select(lease => lease.LeaseId)];
        var heartbeats = Task.Run(
            async () =>
            {
                // One worker sends its heartbeats one after the other, while its jobs complete.
                for (var i = 0; i < 10; i++)
                {
                    await Client.HeartbeatAsync(workerId, leaseIds);
                }
            },
            TestContext.Current.CancellationToken);
        var completions = leases.Select(lease => Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = lease.LeaseId }));

        await Task.WhenAll([heartbeats, .. completions]);

        Assert.Equal(20, leases.Count);
        foreach (var lease in leases)
        {
            Assert.Equal(JobStatus.Succeeded, (await _harness.LoadJobAsync(lease.JobId)).Status);
        }

        var last = await Client.HeartbeatAsync(workerId, leaseIds);
        Assert.Equal(leaseIds, last.Lost);
    }

    [Fact]
    public async Task An_invalid_worker_id_is_an_invalid_argument()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() => Client.HeartbeatAsync(" "));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("worker_id: ", exception.Status.Detail, StringComparison.Ordinal);
    }
}
