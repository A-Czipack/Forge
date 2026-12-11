using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>
/// A terminal status is final: every transition is rejected and leaves the job unchanged, except a cancellation of a
/// job already Cancelled, accepted without effect (F019 Q1).
/// </summary>
public sealed class JobTerminalStateTests : JobTestBase
{
    public static TheoryData<JobStatus> TerminalStatuses => [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Cancelled];

    [Fact]
    public void Only_succeeded_failed_and_cancelled_are_terminal()
    {
        Assert.Equal(
            [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Cancelled],
            Enum.GetValues<JobStatus>().Where(status => status.IsTerminal()));
    }

    [Theory]
    [MemberData(nameof(TerminalStatuses))]
    public void Lease_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(status, (job, now) => job.Lease("worker-2", now, LeaseDuration), DomainErrorCode.InvalidTransition);

    [Theory]
    [MemberData(nameof(TerminalStatuses))]
    public void ExtendLease_with_the_last_lease_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(status, (job, now) => job.ExtendLease(LastLeaseOf(job), now, LeaseDuration), DomainErrorCode.LeaseMismatch);

    [Theory]
    [MemberData(nameof(TerminalStatuses))]
    public void Complete_with_another_lease_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(status, (job, now) => job.Complete(LeaseId.New(now), Json("{}"), now), DomainErrorCode.LeaseMismatch);

    [Theory]
    [MemberData(nameof(TerminalStatuses))]
    public void Fail_with_another_lease_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(
            status,
            (job, now) => job.Fail(LeaseId.New(now), FailureKind.Retryable, new ExecutionError("Io", "Late."), now, Retry, NoJitter),
            DomainErrorCode.LeaseMismatch);

    [Theory]
    [MemberData(nameof(TerminalStatuses))]
    public void ExpireLease_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(status, (job, now) => job.ExpireLease(now, Retry, NoJitter), DomainErrorCode.InvalidTransition);

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Failed)]
    public void RequestCancel_is_rejected(JobStatus status) =>
        AssertRejectedWithoutEffect(status, (job, now) => job.RequestCancel(now), DomainErrorCode.InvalidTransition);

    [Fact]
    public void RequestCancel_on_a_cancelled_job_is_accepted_without_effect()
    {
        var job = JobIn(JobStatus.Cancelled);
        var before = Snapshot(job);
        Now += LeaseDuration * 2;

        AssertReplayed(job.RequestCancel(Now));

        Assert.Equal(before, Snapshot(job));
    }

    private void AssertRejectedWithoutEffect(JobStatus status, Func<Job, DateTimeOffset, TransitionResult> transition, DomainErrorCode expected)
    {
        var job = JobIn(status);
        var before = Snapshot(job);
        Now += LeaseDuration * 2;

        AssertRejected(transition(job, Now), expected);

        Assert.Equal(before, Snapshot(job));
    }

    /// <summary>The lease of the last attempt, or a fresh one for a job cancelled before any attempt.</summary>
    private static LeaseId LastLeaseOf(Job job) =>
        job.Attempts.Count > 0 ? job.Attempts[^1].LeaseId : LeaseId.New(job.CreatedAt);
}
