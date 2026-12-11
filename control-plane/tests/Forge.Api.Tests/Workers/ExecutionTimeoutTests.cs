using Forge.Api.Tests.Jobs;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// Execution timeout of an attempt (F020) through the worker protocol and the lease reaper, against PostgreSQL, with a
/// manual clock: the lease never goes beyond the deadline of the attempt, which then ends <c>Timeout</c>.
/// </summary>
public sealed class ExecutionTimeoutTests(ForgeApiDatabaseFactory factory)
{
    private static readonly TimeSpan _leaseDuration = WorkerProtocolHarness.LeaseDuration;

    [Fact]
    public async Task A_lease_shorter_than_the_timeout_is_extended_up_to_the_deadline_and_never_beyond()
    {
        await using var harness = new WorkerProtocolHarness(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(timeout: TimeSpan.FromSeconds(60));
        var start = harness.Clock.UtcNow;
        Assert.Equal(Timestamp.FromDateTimeOffset(start + TimeSpan.FromSeconds(60)), leased.Deadline);
        Assert.Equal(Timestamp.FromDateTimeOffset(start + _leaseDuration), leased.LeaseExpiresAt);

        DateTimeOffset[] expected = [start + TimeSpan.FromSeconds(50), start + TimeSpan.FromSeconds(60), start + TimeSpan.FromSeconds(60)];
        int[] heartbeatsAt = [20, 40, 55];
        for (var i = 0; i < heartbeatsAt.Length; i++)
        {
            harness.Clock.Advance(start + TimeSpan.FromSeconds(heartbeatsAt[i]) - harness.Clock.UtcNow);
            var response = await harness.Client.HeartbeatAsync(workerId, leased.LeaseId);

            // extended_until stays the common expiry; the capped lease expires earlier, as the worker knows by the deadline.
            Assert.Empty(response.Lost);
            Assert.Equal(Timestamp.FromDateTimeOffset(harness.Clock.UtcNow + _leaseDuration), response.ExtendedUntil);
            Assert.Equal(expected[i], (await harness.LoadJobAsync(leased.JobId)).CurrentLease!.ExpiresAt);
        }
    }

    [Fact]
    public async Task A_timeout_shorter_than_the_lease_caps_the_lease_granted_at_the_deadline()
    {
        await using var harness = new WorkerProtocolHarness(factory);
        var (_, leased) = await harness.LeaseNewJobAsync(timeout: TimeSpan.FromSeconds(10));
        var deadline = harness.Clock.UtcNow + TimeSpan.FromSeconds(10);

        Assert.Equal(Timestamp.FromDateTimeOffset(deadline), leased.Deadline);
        Assert.Equal(leased.Deadline, leased.LeaseExpiresAt);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(deadline, job.CurrentLease!.ExpiresAt);
        Assert.Equal(deadline, job.Deadline);
    }

    [Fact]
    public async Task After_the_deadline_the_outcome_is_refused_and_the_heartbeat_reports_the_lease_lost()
    {
        await using var harness = new WorkerProtocolHarness(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(timeout: TimeSpan.FromSeconds(10));
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        await harness.Client.HeartbeatAsync(workerId, leased.LeaseId);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        var rowVersion = await harness.RowVersionAsync(leased.JobId);

        var complete = await Assert.ThrowsAsync<RpcException>(() =>
            harness.Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId }));
        var fail = await Assert.ThrowsAsync<RpcException>(() =>
            harness.Client.FailJobAsync(new FailJobRequest
            {
                LeaseId = leased.LeaseId,
                Kind = FailureKind.Retryable,
                ErrorCode = "io",
                ErrorMessage = "Broken pipe.",
            }));
        var heartbeat = await harness.Client.HeartbeatAsync(workerId, leased.LeaseId);

        Assert.Equal(StatusCode.FailedPrecondition, complete.StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, fail.StatusCode);
        Assert.Equal([leased.LeaseId], heartbeat.Lost);
        Assert.Null(heartbeat.ExtendedUntil);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(AttemptOutcome.Running, Assert.Single(job.Attempts).Outcome);
        Assert.Equal(rowVersion, await harness.RowVersionAsync(leased.JobId));
    }

    [Fact]
    public async Task The_reaper_ends_a_timed_out_attempt_in_timeout_and_queues_the_job_after_the_retry_delay()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3, timeout: TimeSpan.FromSeconds(10));

        harness.Clock.Advance(TimeSpan.FromSeconds(11));
        var passAt = harness.Clock.UtcNow;
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(AttemptOutcome.Timeout, expired.Outcome);
        Assert.Equal(JobStatus.Queued, expired.Status);
        Assert.Equal(workerId, expired.WorkerId);
        var job = await harness.LoadJobAsync(leased.JobId);
        var timeout = new ExecutionError("Timeout", "The attempt exceeded its timeout of 10 s.");
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(passAt + WorkerProtocolHarness.FirstRetryDelay, job.AvailableAt);
        Assert.Equal(timeout, job.LastError);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Timeout, attempt.Outcome);
        Assert.Equal(timeout, attempt.Error);
        Assert.Equal(passAt, attempt.FinishedAt);

        // The next attempt has a deadline of its own, from its start.
        harness.Clock.Advance(WorkerProtocolHarness.FirstRetryDelay);
        var second = await harness.LeaseAsync(workerId);
        Assert.Equal(2u, second.Attempt);
        Assert.Equal(Timestamp.FromDateTimeOffset(harness.Clock.UtcNow + TimeSpan.FromSeconds(10)), second.Deadline);
    }

    [Fact]
    public async Task A_timeout_on_the_last_attempt_fails_the_job()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (_, leased) = await harness.LeaseNewJobAsync(maxAttempts: 1, timeout: TimeSpan.FromSeconds(10));

        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(AttemptOutcome.Timeout, expired.Outcome);
        Assert.Equal(JobStatus.Failed, expired.Status);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("Timeout", job.LastError!.Code);
        Assert.Equal(harness.Clock.UtcNow, job.FinishedAt);
    }

    [Fact]
    public async Task A_timeout_of_a_job_whose_cancellation_was_requested_cancels_it()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (_, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3, timeout: TimeSpan.FromSeconds(10));
        await harness.UpdateJobAsync(leased.JobId, job => JobTestData.Apply(job.RequestCancel(harness.Clock.UtcNow)));

        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(new { Outcome = AttemptOutcome.Timeout, Status = JobStatus.Cancelled }, new { expired.Outcome, expired.Status });
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(1, job.AttemptCount);
        Assert.Equal("Timeout", job.LastError!.Code);
    }

    [Fact]
    public async Task A_lease_expired_before_the_deadline_stays_lease_expired()
    {
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory);
        var (_, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3, timeout: TimeSpan.FromSeconds(60));

        // Silent worker: its lease expires at +30 s; the reaper passes after the deadline.
        harness.Clock.Advance(TimeSpan.FromSeconds(65));
        var expired = Assert.Single(await harness.ReapAsync());

        Assert.Equal(AttemptOutcome.LeaseExpired, expired.Outcome);
        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
    }

    [Fact]
    public async Task A_job_without_timeout_has_no_deadline_and_its_lease_is_extended_without_limit()
    {
        await using var harness = new WorkerProtocolHarness(factory);
        var (workerId, leased) = await harness.LeaseNewJobAsync();
        Assert.Null(leased.Deadline);

        for (var i = 0; i < 10; i++)
        {
            harness.Clock.Advance(TimeSpan.FromSeconds(20));
            Assert.Empty((await harness.Client.HeartbeatAsync(workerId, leased.LeaseId)).Lost);
        }

        var job = await harness.LoadJobAsync(leased.JobId);
        Assert.Null(job.Deadline);
        Assert.Equal(harness.Clock.UtcNow + _leaseDuration, job.CurrentLease!.ExpiresAt);
        await harness.Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId });
        Assert.Equal(JobStatus.Succeeded, (await harness.LoadJobAsync(leased.JobId)).Status);
    }
}
