using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>[*] → Queued (submission) and Queued → Running (lease), plus lease extension.</summary>
public sealed class JobSubmitAndLeaseTests : JobTestBase
{
    [Fact]
    public void Submit_creates_a_queued_job_without_attempt()
    {
        var job = NewJob(maxAttempts: 5);

        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(7, job.Id.Value.Version);
        Assert.Equal(CsvTransform, job.Type);
        Assert.Equal("artifact://in", job.Payload.GetProperty("input").GetString());
        Assert.Equal(5, job.MaxAttempts);
        Assert.Equal(ClientId, job.ClientId);
        Assert.Null(job.IdempotencyKey);
        Assert.Null(job.RetryOf);
        Assert.Empty(job.Attempts);
        Assert.Null(job.CurrentLease);
        Assert.False(job.CancelRequested);
        Assert.Null(job.Result);
        Assert.Null(job.LastError);
        Assert.Equal(Now, job.CreatedAt);
        Assert.Equal(Now, job.AvailableAt);
        Assert.Null(job.StartedAt);
        Assert.Null(job.FinishedAt);
    }

    [Fact]
    public void Submit_rejects_invalid_arguments()
    {
        var payload = Json("{}");

        Assert.Throws<ArgumentOutOfRangeException>(() => Job.Submit(CsvTransform, payload, 0, null, null, ClientId, null, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => Job.Submit(CsvTransform, payload, 3, TimeSpan.Zero, null, ClientId, null, Now));
        Assert.Throws<ArgumentException>(() => Job.Submit(CsvTransform, payload, 3, null, new Dictionary<string, string> { [" "] = "x" }, ClientId, null, Now));
        Assert.Throws<ArgumentException>(() => Job.Submit(CsvTransform, Json("[1, 2]"), 3, null, null, ClientId, null, Now));
        Assert.Throws<ArgumentException>(() => Job.Submit(CsvTransform, payload, 3, null, null, ClientId, null, Now.ToOffset(TimeSpan.FromHours(1))));
        Assert.Throws<ArgumentException>(() => Job.Submit(CsvTransform, payload, 3, null, null, " ", null, Now));
        Assert.Throws<ArgumentException>(() => Job.Submit(CsvTransform, payload, 3, null, null, ClientId, "", Now));
    }

    [Fact]
    public void Submit_keeps_the_idempotency_key_of_the_client()
    {
        var job = Job.Submit(CsvTransform, Json("{}"), 3, null, null, ClientId, "order-42", Now);

        Assert.Equal(ClientId, job.ClientId);
        Assert.Equal("order-42", job.IdempotencyKey);
    }

    [Fact]
    public void Submit_of_a_retry_links_the_new_job_to_the_failed_one_and_leaves_it_as_it_is()
    {
        var failed = JobIn(JobStatus.Failed);
        var before = Snapshot(failed);
        Now += TimeSpan.FromMinutes(5);

        var retry = Job.Submit(failed.Type, failed.Payload, failed.MaxAttempts, failed.Timeout, failed.Labels, failed.ClientId, null, Now, failed.Id);

        Assert.Equal(failed.Id, retry.RetryOf);
        Assert.NotEqual(failed.Id, retry.Id);
        Assert.Equal(JobStatus.Queued, retry.Status);
        Assert.Equal(0, retry.AttemptCount);
        Assert.Null(retry.LastError);
        Assert.Equal(Now, retry.CreatedAt);
        Assert.Equal(before, Snapshot(failed));
    }

    [Fact]
    public void Submit_keeps_the_timeout_and_a_copy_of_the_labels()
    {
        var labels = new Dictionary<string, string> { ["tenant"] = "billing" };

        var job = Job.Submit(CsvTransform, Json("{}"), 3, TimeSpan.FromMinutes(10), labels, ClientId, null, Now);
        labels["tenant"] = "changed";

        Assert.Equal(TimeSpan.FromMinutes(10), job.Timeout);
        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "billing" }, job.Labels);
    }

    [Fact]
    public void Submit_without_timeout_nor_labels_leaves_them_unset()
    {
        var job = Job.Submit(CsvTransform, Json("{}"), 3, null, new Dictionary<string, string>(), ClientId, null, Now);

        Assert.Null(job.Timeout);
        Assert.Null(job.Labels);
    }

    [Fact]
    public void Lease_moves_a_queued_job_to_running_with_a_new_attempt()
    {
        var job = NewJob();

        AssertApplied(job.Lease(WorkerId, Now, LeaseDuration));

        Assert.Equal(JobStatus.Running, job.Status);
        var lease = Assert.IsType<Lease>(job.CurrentLease);
        Assert.Equal(WorkerId, lease.WorkerId);
        Assert.Equal(Now + LeaseDuration, lease.ExpiresAt);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(1, attempt.Number);
        Assert.Equal(lease.Id, attempt.LeaseId);
        Assert.Equal(WorkerId, attempt.WorkerId);
        Assert.Equal(AttemptOutcome.Running, attempt.Outcome);
        Assert.Equal(Now, attempt.StartedAt);
        Assert.Null(attempt.FinishedAt);
        Assert.Equal(Now, job.StartedAt);
    }

    [Fact]
    public void Lease_after_a_retry_starts_a_new_attempt_with_a_new_lease()
    {
        var job = NewJob();
        var firstStart = Now;
        var first = Lease(job);
        AssertApplied(job.Fail(first, FailureKind.Retryable, new ExecutionError("Io", "Disk full."), Now, Retry, NoJitter));
        Now += TimeSpan.FromSeconds(5);

        var second = Lease(job, "worker-2");

        Assert.NotEqual(first, second);
        Assert.Equal([1, 2], job.Attempts.Select(attempt => attempt.Number));
        Assert.Equal("worker-2", job.Attempts[1].WorkerId);
        Assert.Equal(firstStart, job.StartedAt);
    }

    [Fact]
    public void Lease_is_rejected_on_a_running_job()
    {
        var job = JobIn(JobStatus.Running);
        var before = Snapshot(job);

        AssertRejected(job.Lease("worker-2", Now, LeaseDuration), DomainErrorCode.InvalidTransition);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void Lease_rejects_invalid_arguments()
    {
        var job = NewJob();

        Assert.Throws<ArgumentException>(() => job.Lease(" ", Now, LeaseDuration));
        Assert.Throws<ArgumentOutOfRangeException>(() => job.Lease(WorkerId, Now, TimeSpan.Zero));
        Assert.Equal(JobStatus.Queued, job.Status);
    }

    [Fact]
    public void ExtendLease_keeps_the_lease_valid_beyond_its_initial_duration()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(20);

        AssertApplied(job.ExtendLease(leaseId, Now, LeaseDuration));

        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(leaseId, job.CurrentLease!.Id);
        Assert.Equal(Now + LeaseDuration, job.CurrentLease.ExpiresAt);
        Now += TimeSpan.FromSeconds(20);
        AssertApplied(job.Complete(leaseId, Json("{}"), Now));
    }

    [Fact]
    public void ExtendLease_never_shortens_the_lease()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        var expiresAt = job.CurrentLease!.ExpiresAt;

        AssertApplied(job.ExtendLease(leaseId, Now, TimeSpan.FromSeconds(1)));

        Assert.Equal(expiresAt, job.CurrentLease.ExpiresAt);
    }

    [Fact]
    public void ExtendLease_is_rejected_with_another_lease()
    {
        var job = JobIn(JobStatus.Running);
        var before = Snapshot(job);

        AssertRejected(job.ExtendLease(LeaseId.New(Now), Now, LeaseDuration), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }

    [Fact]
    public void ExtendLease_is_rejected_once_the_lease_has_expired()
    {
        var job = NewJob();
        var leaseId = Lease(job);
        Now += LeaseDuration;
        var before = Snapshot(job);

        AssertRejected(job.ExtendLease(leaseId, Now, LeaseDuration), DomainErrorCode.LeaseMismatch);

        Assert.Equal(before, Snapshot(job));
    }
}
