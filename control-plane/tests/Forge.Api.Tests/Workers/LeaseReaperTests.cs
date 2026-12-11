using Forge.Api.Tests.Jobs;
using Forge.Application;
using Forge.Application.Jobs;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Job = Forge.Domain.Jobs.Job;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// Passes of the lease reaper (<see cref="ReapExpiredLeases"/>, F016) on a database of their own, with a manual clock,
/// and the worker protocol around them.
/// </summary>
public sealed class LeaseReaperTests(ForgeApiDatabaseFactory factory)
{
    private static readonly TimeSpan _leaseDuration = WorkerProtocolHarness.LeaseDuration;
    private static readonly TimeSpan _microsecond = TimeSpan.FromMicroseconds(1);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_expired_lease_ends_its_attempt_and_queues_the_job_again_for_another_worker()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var jobType = WorkerProtocolHarness.NewJobType();
        var gone = await harness.RegisterAsync(jobType);
        var submitted = await harness.SubmitAsync(jobType, maxAttempts: 3);
        var first = await harness.LeaseAsync(gone);

        // The lease expires exactly at the time of the pass.
        harness.Clock.Advance(_leaseDuration);
        var passAt = harness.Clock.UtcNow;
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(new ExpiredLease(submitted.Id, LeaseIdOf(first), gone, 1, JobStatus.Queued, AttemptOutcome.LeaseExpired), expired);
        var job = await harness.LoadJobAsync(first.JobId);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(passAt + WorkerProtocolHarness.FirstRetryDelay, job.AvailableAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.FinishedAt);
        Assert.Equal(1, job.AttemptCount);
        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.LeaseExpired, attempt.Outcome);
        Assert.Equal(ExecutionError.LeaseExpired, attempt.Error);
        Assert.Equal(passAt, attempt.FinishedAt);

        // Another worker gets it as attempt 2, once the retry delay has passed.
        var other = await harness.RegisterAsync(jobType);
        Assert.Empty((await harness.Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = other, MaxJobs = 1 })).Jobs);
        harness.Clock.Advance(WorkerProtocolHarness.FirstRetryDelay);
        var second = await harness.LeaseAsync(other);
        Assert.Equal(first.JobId, second.JobId);
        Assert.Equal(2u, second.Attempt);
        Assert.NotEqual(first.LeaseId, second.LeaseId);

        // The first worker can report nothing any more.
        var late = await Assert.ThrowsAsync<RpcException>(() =>
            harness.Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = first.LeaseId }));
        Assert.Equal(StatusCode.FailedPrecondition, late.StatusCode);
        Assert.Equal([first.LeaseId], (await harness.Client.HeartbeatAsync(gone, first.LeaseId)).Lost);

        await harness.Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = second.LeaseId });
        job = await harness.LoadJobAsync(first.JobId);
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal([AttemptOutcome.LeaseExpired, AttemptOutcome.Succeeded], job.Attempts.Select(a => a.Outcome));
        Assert.Equal([gone, other], job.Attempts.Select(a => a.WorkerId));
    }

    [Fact]
    public async Task An_expired_lease_on_the_last_allowed_attempt_fails_the_job()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(maxAttempts: 1);

        harness.Clock.Advance(_leaseDuration + TimeSpan.FromSeconds(3));
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(JobStatus.Failed, expired.Status);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(harness.Clock.UtcNow, job.FinishedAt);
        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
        Assert.Empty((await harness.Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
    }

    [Fact]
    public async Task An_expired_lease_of_a_job_whose_cancellation_was_requested_cancels_it_without_new_attempt()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3);
        await harness.UpdateJobAsync(leased.JobId, job => JobTestData.Apply(job.RequestCancel(harness.Clock.UtcNow)));

        harness.Clock.Advance(_leaseDuration);
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(JobStatus.Cancelled, expired.Status);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(harness.Clock.UtcNow, job.FinishedAt);
        Assert.Equal(1, job.AttemptCount);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
        Assert.Empty((await harness.Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 })).Jobs);
    }

    [Fact]
    public async Task A_lease_extended_by_heartbeat_or_not_expired_yet_is_left_untouched()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await harness.RegisterAsync(jobType);
        await harness.SubmitAsync(jobType);
        await harness.SubmitAsync(jobType);
        var extended = await harness.LeaseAsync(workerId);
        harness.Clock.Advance(TimeSpan.FromSeconds(20));
        await harness.Client.HeartbeatAsync(workerId, extended.LeaseId);
        var recent = await harness.LeaseAsync(workerId);

        // Both leases expire 50 s after the start: a microsecond before, past the initial expiry of the first one.
        harness.Clock.Advance(_leaseDuration - _microsecond);
        var before = await SnapshotAsync(harness, extended, recent);

        Assert.Empty(await harness.ReapAsync());
        Assert.Equal(before, await SnapshotAsync(harness, extended, recent));
        Assert.All(before, snapshot => Assert.Equal(JobStatus.Running, snapshot.Status));

        harness.Clock.Advance(_microsecond);
        Assert.Equal(
            new[] { extended.JobId, recent.JobId }.Order(StringComparer.Ordinal),
            (await harness.ReapAsync()).Select(lease => lease.JobId.Value.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_pass_expires_the_longest_expired_leases_first_batch_after_batch()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(
            factory,
            builder => builder.UseSetting("LeaseReaper:BatchSize", "2"));
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await harness.RegisterAsync(jobType);
        var start = harness.Clock.UtcNow;

        // Five leases expiring one second apart, saved in another order.
        var jobs = LeasedJobs(jobType, workerId, start, [3, 0, 4, 1, 2]);
        await harness.SaveJobsAsync(jobs);

        harness.Clock.Advance(_leaseDuration + TimeSpan.FromSeconds(10));
        var expired = await harness.ReapAsync();

        Assert.Equal(jobs.OrderBy(job => job.CurrentLease!.ExpiresAt).Select(job => job.Id), expired.Select(lease => lease.JobId));
        Assert.Empty(await harness.ReapAsync());
    }

    [Fact]
    public async Task Two_reapers_in_parallel_expire_each_of_250_leases_exactly_once()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await harness.RegisterAsync(jobType);
        var jobs = LeasedJobs(jobType, workerId, harness.Clock.UtcNow, [.. Enumerable.Range(0, 250)]);
        await harness.SaveJobsAsync(jobs);

        harness.Clock.Advance(_leaseDuration + TimeSpan.FromMinutes(5));
        var passes = await Task.WhenAll(harness.ReapAsync(), harness.ReapAsync());

        var expired = passes.SelectMany(pass => pass).ToList();
        Assert.Equal(250, expired.Count);
        Assert.Equal(jobs.Select(job => job.Id.Value).Order(), expired.Select(lease => lease.JobId.Value).Order());
        Assert.All(passes, pass => Assert.Equal(pass.OrderBy(lease => ExpiryOf(jobs, lease.JobId)), pass));

        await using var scope = harness.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<ForgeDbContext>().Jobs.AsNoTracking().ToListAsync(_cancellationToken);
        Assert.Equal(250, stored.Count);
        Assert.All(stored, job =>
        {
            Assert.Equal(JobStatus.Queued, job.Status);
            Assert.Equal(1, job.AttemptCount);
            Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
        });
    }

    private static LeaseId LeaseIdOf(LeasedJob job) =>
        LeaseId.TryParse(job.LeaseId, out var leaseId) ? leaseId : throw new InvalidOperationException($"Malformed lease id {job.LeaseId}.");

    private static DateTimeOffset ExpiryOf(IEnumerable<Job> jobs, JobId jobId) => jobs.Single(job => job.Id == jobId).CurrentLease!.ExpiresAt;

    /// <summary>Running jobs of the type, leased to the worker at <paramref name="start"/> plus the given numbers of seconds.</summary>
    private static List<Job> LeasedJobs(string jobType, string workerId, DateTimeOffset start, int[] offsets) =>
        [.. offsets.Select(offset =>
        {
            var job = Job.Submit(
                JobType.Parse(jobType),
                JobTestData.Json("""{ "input": "artifact://in" }"""),
                maxAttempts: 3,
                timeout: null,
                labels: null,
                ClientIds.Anonymous,
                idempotencyKey: null,
                start);
            JobTestData.Apply(job.Lease(workerId, start + TimeSpan.FromSeconds(offset), _leaseDuration));
            return job;
        })];

    /// <summary>What the reaper must not change: status, lease, attempts and row version.</summary>
    private static async Task<List<(JobStatus Status, Lease? Lease, int Attempts, long RowVersion)>> SnapshotAsync(
        WorkerProtocolHarness harness,
        params LeasedJob[] leased)
    {
        var snapshots = new List<(JobStatus, Lease?, int, long)>();
        foreach (var job in leased)
        {
            var stored = await harness.LoadJobAsync(job.JobId);
            snapshots.Add((stored.Status, stored.CurrentLease, stored.Attempts.Count, await harness.RowVersionAsync(job.JobId)));
        }

        return snapshots;
    }
}
