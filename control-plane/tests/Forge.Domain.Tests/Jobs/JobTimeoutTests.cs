using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Execution timeout (F020): the lease is capped at the deadline of the attempt, which then ends <c>Timeout</c>.</summary>
public sealed class JobTimeoutTests : JobTestBase
{
    private Job NewJobWithTimeout(TimeSpan timeout, int maxAttempts = 3) =>
        Job.Submit(CsvTransform, Json("""{ "input": "artifact://in" }"""), maxAttempts, timeout, labels: null, ClientId, idempotencyKey: null, Now);

    [Fact]
    public void Lease_is_capped_at_the_deadline_of_the_attempt()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10));
        var start = Now;

        Lease(job);

        Assert.Equal(start + TimeSpan.FromSeconds(10), job.Deadline);
        Assert.Equal(job.Deadline, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void Lease_shorter_than_the_timeout_keeps_its_duration()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(60));
        var start = Now;

        Lease(job);

        Assert.Equal(start + LeaseDuration, job.CurrentLease!.ExpiresAt);
        Assert.Equal(start + TimeSpan.FromSeconds(60), job.Deadline);
    }

    [Fact]
    public void ExtendLease_never_goes_beyond_the_deadline()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(60));
        var start = Now;
        var leaseId = Lease(job);

        Now = start + TimeSpan.FromSeconds(20);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Assert.Equal(start + TimeSpan.FromSeconds(50), job.CurrentLease!.ExpiresAt);

        Now = start + TimeSpan.FromSeconds(40);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Assert.Equal(start + TimeSpan.FromSeconds(60), job.CurrentLease!.ExpiresAt);

        Now = start + TimeSpan.FromSeconds(55);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Assert.Equal(start + TimeSpan.FromSeconds(60), job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void Lease_without_timeout_has_no_deadline_and_is_extended_without_limit()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Assert.Null(job.Deadline);

        for (var i = 0; i < 1_000; i++)
        {
            Now += TimeSpan.FromSeconds(20);
            AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        }

        Assert.Equal(Now + LeaseDuration, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void Deadline_of_a_new_attempt_starts_from_the_start_of_that_attempt()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10));
        Lease(job);
        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));
        Now = job.AvailableAt;

        Lease(job);

        Assert.Equal(Now + TimeSpan.FromSeconds(10), job.Deadline);
        Assert.Equal(job.Deadline, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void Deadline_is_null_once_the_attempt_has_ended()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10));
        Assert.Null(job.Deadline);
        var leaseId = Lease(job);

        AssertApplied(job.Complete(leaseId, Json("""{ "output": "artifact://out" }"""), Now));

        Assert.Null(job.Deadline);
    }

    [Fact]
    public void Outcome_and_heartbeat_after_the_deadline_are_rejected_without_effect()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(60));
        var start = Now;
        var leaseId = Lease(job);
        Now = start + TimeSpan.FromSeconds(20);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Now = start + TimeSpan.FromSeconds(40);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Now = start + TimeSpan.FromSeconds(60);
        var before = Snapshot(job);

        AssertRejected(job.Complete(leaseId, Json("""{ "output": "artifact://out" }"""), Now), DomainErrorCode.LeaseMismatch);
        AssertRejected(
            job.Fail(leaseId, FailureKind.Retryable, new ExecutionError("Io", "Broken pipe."), Now, Retry, NoJitter),
            DomainErrorCode.LeaseMismatch);
        AssertRejected(job.ExtendLease(leaseId, Now, LeaseDuration), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void ExpireLease_at_the_deadline_ends_the_attempt_in_timeout_and_queues_the_job_after_the_retry_delay()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10), maxAttempts: 2);
        Lease(job);
        Now += TimeSpan.FromSeconds(12);

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        var timeout = ExecutionError.Timeout(TimeSpan.FromSeconds(10));
        Assert.Equal(new ExecutionError("Timeout", "The attempt exceeded its timeout of 10 s."), timeout);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(Now + TimeSpan.FromSeconds(5), job.AvailableAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.Deadline);
        Assert.Equal(timeout, job.LastError);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Timeout, attempt.Outcome);
        Assert.Equal(timeout, attempt.Error);
        Assert.Equal(Now, attempt.FinishedAt);
    }

    [Fact]
    public void ExpireLease_at_the_deadline_of_the_last_attempt_fails_the_job()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10), maxAttempts: 1);
        Lease(job);
        Now += TimeSpan.FromSeconds(10);

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("Timeout", job.LastError!.Code);
        Assert.Equal(AttemptOutcome.Timeout, Assert.Single(job.Attempts).Outcome);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void ExpireLease_at_the_deadline_cancels_the_job_when_a_cancellation_was_requested()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(10));
        Lease(job);
        AssertApplied(job.RequestCancel(Now));
        Now += TimeSpan.FromSeconds(10);

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal("Timeout", job.LastError!.Code);
        Assert.Equal(AttemptOutcome.Timeout, Assert.Single(job.Attempts).Outcome);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void ExpireLease_of_a_lease_expired_before_the_deadline_stays_lease_expired()
    {
        var job = NewJobWithTimeout(TimeSpan.FromSeconds(60));
        var start = Now;
        Lease(job);

        // Silent worker: the lease expires at +30 s; the reaper passes after the deadline.
        Now = start + TimeSpan.FromSeconds(65);
        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(ExecutionError.LeaseExpired, job.LastError);
        Assert.Equal(AttemptOutcome.LeaseExpired, Assert.Single(job.Attempts).Outcome);
    }
}
