using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Progress of a job (F021): recorded by the heartbeat of a valid lease, reset by each new attempt.</summary>
public sealed class JobProgressTests : JobTestBase
{
    [Fact]
    public void A_job_has_no_progress_until_its_worker_reports_one()
    {
        var job = NewJob();
        Assert.Null(job.Progress);

        var leaseId = Lease(job);
        Assert.Null(job.Progress);

        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Assert.Null(job.Progress);
    }

    [Fact]
    public void ExtendLease_records_the_reported_progress_at_the_time_of_the_heartbeat()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(10);

        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, 0.42f, "step 2"));

        Assert.Equal(0.42f, job.Progress!.Value);
        Assert.Equal("step 2", job.Progress.Message);
        Assert.Equal(Now, job.Progress.UpdatedAt);
        Assert.Equal(Now + LeaseDuration, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void A_missing_field_leaves_its_previous_value_unchanged()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, 0.2f, "step 1"));
        var first = job.Progress;

        // A heartbeat without progress changes nothing, not even the time.
        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));
        Assert.Same(first, job.Progress);

        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, 0.5f));
        Assert.Equal((0.5f, "step 1", Now), (job.Progress!.Value, job.Progress.Message, job.Progress.UpdatedAt));

        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, progressMessage: "step 2"));
        Assert.Equal((0.5f, "step 2", Now), (job.Progress!.Value, job.Progress.Message, job.Progress.UpdatedAt));
    }

    [Theory]
    [InlineData(1.5f, 1f)]
    [InlineData(-0.2f, 0f)]
    [InlineData(float.PositiveInfinity, 1f)]
    [InlineData(float.NegativeInfinity, 0f)]
    [InlineData(0f, 0f)]
    [InlineData(1f, 1f)]
    public void A_value_out_of_range_is_brought_back_into_it(float reported, float recorded)
    {
        var job = NewJob();
        var leaseId = Lease(job);

        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, reported));

        Assert.Equal(recorded, job.Progress!.Value);
    }

    [Fact]
    public void A_NaN_value_is_ignored_and_never_rejects_the_heartbeat()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, 0.3f, "step 1"));
        var before = job.Progress;

        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, float.NaN));

        Assert.Same(before, job.Progress);
        Assert.Equal(Now + LeaseDuration, job.CurrentLease!.ExpiresAt);
    }

    [Fact]
    public void A_message_too_long_is_truncated()
    {
        var job = NewJob();
        var leaseId = Lease(job);

        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, progressMessage: new string('a', 600)));

        Assert.Equal(new string('a', Progress.MaxMessageLength), job.Progress!.Message);
        Assert.Null(job.Progress.Value);
    }

    [Fact]
    public void A_lease_that_is_not_valid_records_no_progress()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        var before = Snapshot(job);

        AssertRejected(job.ExtendLease(LeaseId.New(Now), Now, LeaseDuration, 0.5f, "foreign"), DomainErrorCode.LeaseMismatch);
        Now += LeaseDuration;
        AssertRejected(job.ExtendLease(leaseId, Now, LeaseDuration, 0.5f, "expired"), DomainErrorCode.LeaseMismatch);

        Assert.Null(job.Progress);
        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void A_new_attempt_resets_the_progress_of_the_previous_one()
    {
        var job = NewJob();
        var first = Lease(job);
        AssertApplied(job.ExtendLease(first, Now, LeaseDuration, 0.7f, "attempt 1"));
        AssertApplied(job.Fail(first, FailureKind.Retryable, new ExecutionError("network_error", "Reset."), Now, Retry, NoJitter));

        // Queued again: the progress of the last attempt is still shown.
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(0.7f, job.Progress!.Value);

        Now = job.AvailableAt;
        var second = Lease(job);
        Assert.Null(job.Progress);

        Now += TimeSpan.FromSeconds(10);
        AssertApplied(job.ExtendLease(second, Now, LeaseDuration, 0.1f));
        Assert.Equal((0.1f, null, Now), (job.Progress!.Value, job.Progress.Message, job.Progress.UpdatedAt));
    }

    [Fact]
    public void The_last_progress_is_kept_when_the_job_ends()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration, 0.9f, "almost"));
        var reported = job.Progress;

        Now += TimeSpan.FromSeconds(5);
        AssertApplied(job.Complete(leaseId, Json("""{ "output": "artifact://out" }"""), Now));

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Same(reported, job.Progress);
    }
}
