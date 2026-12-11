using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Lease expiry (Running → Queued / Failed / Cancelled) and client cancellation.</summary>
public sealed class JobExpireAndCancelTests : JobTestBase
{
    [Fact]
    public void ExpireLease_queues_the_job_again_after_the_retry_delay_while_attempts_remain()
    {
        var job = NewJob(maxAttempts: 2);
        Lease(job);
        Now += LeaseDuration;

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(Now + TimeSpan.FromSeconds(5), job.AvailableAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.FinishedAt);
        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.LeaseExpired, attempt.Outcome);
        Assert.Equal(ExecutionError.LeaseExpired, attempt.Error);
        Assert.Equal(Now, attempt.FinishedAt);
    }

    [Fact]
    public void ExpireLease_on_the_last_attempt_fails_the_job()
    {
        var job = NewJob(maxAttempts: 1);
        Lease(job);
        Now += LeaseDuration;

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void ExpireLease_cancels_the_job_when_a_cancellation_was_requested()
    {
        var job = NewJob();
        Lease(job);
        AssertApplied(job.RequestCancel(Now));
        Now += LeaseDuration;

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void ExpireLease_is_rejected_before_the_lease_expires()
    {
        var job = NewJob();
        Lease(job);
        Now += LeaseDuration - TimeSpan.FromTicks(1);
        var before = Snapshot(job);

        AssertRejected(job.ExpireLease(Now, Retry, NoJitter), DomainErrorCode.LeaseNotExpired);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void ExpireLease_is_rejected_on_a_queued_job()
    {
        var job = NewJob();
        var before = Snapshot(job);

        AssertRejected(job.ExpireLease(Now, Retry, NoJitter), DomainErrorCode.InvalidTransition);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void RequestCancel_cancels_a_queued_job_immediately()
    {
        var job = NewJob();

        AssertApplied(job.RequestCancel(Now));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(Now, job.FinishedAt);
        Assert.Empty(job.Attempts);
    }

    [Fact]
    public void RequestCancel_flags_a_running_job_without_changing_its_status()
    {
        var job = NewJob();
        var leaseId = Lease(job);

        AssertApplied(job.RequestCancel(Now));

        Assert.Equal(JobStatus.Running, job.Status);
        Assert.True(job.CancelRequested);
        Assert.Equal(leaseId, job.CurrentLease!.Id);
        Assert.Null(job.FinishedAt);
    }

    [Fact]
    public void RequestCancel_repeated_on_a_running_job_is_accepted_without_effect()
    {
        var job = JobIn(JobStatus.Running);
        AssertApplied(job.RequestCancel(Now));
        var before = Snapshot(job);

        AssertReplayed(job.RequestCancel(Now));

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void A_running_job_flagged_for_cancellation_keeps_its_lease_extendable()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.RequestCancel(Now));

        AssertApplied(job.ExtendLease(leaseId, Now + TimeSpan.FromSeconds(10), LeaseDuration));
    }
}
