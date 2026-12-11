using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Running → Queued / Failed / Cancelled when the worker reports a failure.</summary>
public sealed class JobFailTests : JobTestBase
{
    private static readonly ExecutionError _ioError = new("Io", "Connection reset.");

    [Fact]
    public void Fatal_failure_fails_the_job_and_keeps_the_error()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        var error = new ExecutionError("InvalidPayload", "Unknown column 'x'.");

        AssertApplied(job.Fail(leaseId, FailureKind.Fatal, error, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(error, job.LastError);
        Assert.Null(job.CurrentLease);
        Assert.Equal(Now, job.FinishedAt);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Fatal, attempt.Outcome);
        Assert.Equal(error, attempt.Error);
        Assert.Equal(Now, attempt.FinishedAt);
    }

    [Fact]
    public void Retryable_failure_queues_the_job_again_after_the_retry_delay_while_attempts_remain()
    {
        var job = NewJob(maxAttempts: 2);
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(5);

        AssertApplied(job.Fail(leaseId, FailureKind.Retryable, _ioError, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(Now + TimeSpan.FromSeconds(5), job.AvailableAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.FinishedAt);
        Assert.Equal(_ioError, job.LastError);
        Assert.Equal(AttemptOutcome.Retryable, Assert.Single(job.Attempts).Outcome);
    }

    [Fact]
    public void Retryable_failure_on_the_last_attempt_fails_the_job_and_keeps_the_error()
    {
        var job = NewJob(maxAttempts: 3);
        for (var i = 1; i < 3; i++)
        {
            AssertApplied(job.Fail(Lease(job), FailureKind.Retryable, new ExecutionError("Io", $"Attempt {i}."), Now, Retry, NoJitter));
        }

        var last = new ExecutionError("Io", "Attempt 3.");
        AssertApplied(job.Fail(Lease(job), FailureKind.Retryable, last, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(last, job.LastError);
        Assert.Equal(3, job.AttemptCount);
        Assert.All(job.Attempts, attempt => Assert.Equal(AttemptOutcome.Retryable, attempt.Outcome));
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void Retryable_failure_cancels_the_job_when_a_cancellation_was_requested()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.RequestCancel(Now));

        AssertApplied(job.Fail(leaseId, FailureKind.Retryable, _ioError, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(AttemptOutcome.Retryable, Assert.Single(job.Attempts).Outcome);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void Fatal_failure_fails_the_job_even_when_a_cancellation_was_requested()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.RequestCancel(Now));

        AssertApplied(job.Fail(leaseId, FailureKind.Fatal, _ioError, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
    }

    [Fact]
    public void Cancelled_confirmation_cancels_the_job_when_a_cancellation_was_requested()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.RequestCancel(Now));
        var error = new ExecutionError("Cancelled", "Cancelled on request.");

        AssertApplied(job.Fail(leaseId, FailureKind.Cancelled, error, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Null(job.CurrentLease);
        Assert.Equal(Now, job.FinishedAt);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Cancelled, attempt.Outcome);
        Assert.Equal(error, attempt.Error);
    }

    [Fact]
    public void Cancelled_confirmation_is_rejected_when_no_cancellation_was_requested()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        var before = Snapshot(job);

        AssertRejected(
            job.Fail(leaseId, FailureKind.Cancelled, new ExecutionError("Cancelled", "Shutdown."), Now, Retry, NoJitter),
            DomainErrorCode.CancellationNotRequested);

        Assert.Equal(before, Snapshot(job));
    }

    [Theory]
    [InlineData(FailureKind.Retryable)]
    [InlineData(FailureKind.Fatal)]
    [InlineData(FailureKind.Cancelled)]
    public void Failure_is_rejected_with_another_lease(FailureKind kind)
    {
        var job = JobIn(JobStatus.Running);
        AssertApplied(job.RequestCancel(Now));
        var before = Snapshot(job);

        AssertRejected(job.Fail(LeaseId.New(Now), kind, _ioError, Now, Retry, NoJitter), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Failure_is_rejected_on_a_queued_job()
    {
        var job = NewJob();
        var before = Snapshot(job);

        AssertRejected(job.Fail(LeaseId.New(Now), FailureKind.Fatal, _ioError, Now, Retry, NoJitter), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Failure_after_ExpireLease_is_rejected()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += LeaseDuration;
        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));
        var before = Snapshot(job);

        AssertRejected(job.Fail(leaseId, FailureKind.Retryable, _ioError, Now, Retry, NoJitter), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Theory]
    [InlineData(FailureKind.Retryable)]
    [InlineData(FailureKind.Fatal)]
    public void Failure_replayed_with_the_same_lease_and_kind_is_accepted_without_effect(FailureKind kind)
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.Fail(leaseId, kind, _ioError, Now, Retry, NoJitter));
        var before = Snapshot(job);
        Now += LeaseDuration * 2;

        AssertReplayed(job.Fail(leaseId, kind, new ExecutionError("Other", "Replayed."), Now, Retry, NoJitter));

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Failure_replayed_with_another_kind_is_rejected()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.Fail(leaseId, FailureKind.Retryable, _ioError, Now, Retry, NoJitter));
        var before = Snapshot(job);

        AssertRejected(job.Fail(leaseId, FailureKind.Fatal, _ioError, Now, Retry, NoJitter), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }
}
