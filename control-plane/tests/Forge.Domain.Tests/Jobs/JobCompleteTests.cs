using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Running → Succeeded, fencing and idempotence of the completion.</summary>
public sealed class JobCompleteTests : JobTestBase
{
    [Fact]
    public void Complete_under_a_valid_lease_succeeds_the_job()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(3);

        AssertApplied(job.Complete(leaseId, Json("""{ "output": "artifact://out" }"""), Now));

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal("artifact://out", job.Result!.Value.GetProperty("output").GetString());
        Assert.Null(job.CurrentLease);
        Assert.Equal(Now, job.FinishedAt);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Succeeded, attempt.Outcome);
        Assert.Null(attempt.Error);
        Assert.Equal(Now, attempt.FinishedAt);
    }

    [Fact]
    public void Complete_succeeds_even_when_a_cancellation_was_requested()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.RequestCancel(Now));

        AssertApplied(job.Complete(leaseId, Json("{}"), Now));

        Assert.Equal(JobStatus.Succeeded, job.Status);
    }

    [Fact]
    public void Complete_is_rejected_with_another_lease()
    {
        var job = JobIn(JobStatus.Running);
        var before = Snapshot(job);

        AssertRejected(job.Complete(LeaseId.New(Now), Json("{}"), Now), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Complete_is_rejected_on_a_queued_job()
    {
        var job = NewJob();
        var before = Snapshot(job);

        AssertRejected(job.Complete(LeaseId.New(Now), Json("{}"), Now), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Complete_is_rejected_once_the_lease_has_expired_even_before_it_is_reaped()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += LeaseDuration;
        var before = Snapshot(job);

        AssertRejected(job.Complete(leaseId, Json("{}"), Now), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Complete_after_ExpireLease_is_rejected()
    {
        var job = NewJob();
        var expired = Lease(job);
        Now += LeaseDuration;
        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));
        var before = Snapshot(job);

        AssertRejected(job.Complete(expired, Json("{}"), Now), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Complete_with_a_stale_lease_is_rejected_while_the_new_attempt_runs()
    {
        var job = NewJob();
        var stale = Lease(job);
        Now += LeaseDuration;
        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));
        var current = Lease(job, "worker-2");

        AssertRejected(job.Complete(stale, Json("{}"), Now), DomainErrorCode.LeaseMismatch);
        AssertApplied(job.Complete(current, Json("{}"), Now));

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(AttemptOutcome.LeaseExpired, job.Attempts[0].Outcome);
        Assert.Equal(AttemptOutcome.Succeeded, job.Attempts[1].Outcome);
    }

    [Fact]
    public void Complete_replayed_with_the_same_lease_is_accepted_without_effect()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.Complete(leaseId, Json("""{ "output": "first" }"""), Now));
        var before = Snapshot(job);
        Now += LeaseDuration * 2;

        AssertReplayed(job.Complete(leaseId, Json("""{ "output": "second" }"""), Now));

        Assert.Equal(before, Snapshot(job));
        Assert.Equal("first", job.Result!.Value.GetProperty("output").GetString());
    }

    [Fact]
    public void Complete_rejects_a_result_that_is_not_a_json_object()
    {
        var job = NewJob();
        var leaseId = Lease(job);

        Assert.Throws<ArgumentException>(() => job.Complete(leaseId, Json("42"), Now));
        Assert.Equal(JobStatus.Running, job.Status);
    }
}
