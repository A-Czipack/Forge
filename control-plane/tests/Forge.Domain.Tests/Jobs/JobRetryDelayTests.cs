using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Delay before the next attempt of a job queued again after a failure (F017).</summary>
public sealed class JobRetryDelayTests : JobTestBase
{
    private static readonly ExecutionError _ioError = new("Io", "Connection reset.");

    [Fact]
    public void Each_retryable_failure_doubles_the_delay_up_to_5_minutes_even_after_1000_attempts()
    {
        var job = NewJob(maxAttempts: 1_001);
        var expected = TimeSpan.FromSeconds(5);

        for (var attempt = 1; attempt <= 1_000; attempt++)
        {
            AssertApplied(job.Fail(Lease(job), FailureKind.Retryable, _ioError, Now, Retry, NoJitter));

            Assert.Equal(JobStatus.Queued, job.Status);
            Assert.Equal(expected, job.AvailableAt - Now);
            Now = job.AvailableAt;
            expected = expected * 2 > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : expected * 2;
        }
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 6)]
    public void The_draw_gives_the_jitter_of_the_delay(double draw, int seconds)
    {
        var job = NewJob();

        AssertApplied(job.Fail(Lease(job), FailureKind.Retryable, _ioError, Now, Retry, draw));

        Assert.Equal(Now + TimeSpan.FromSeconds(seconds), job.AvailableAt);
    }

    [Fact]
    public void An_expired_lease_delays_the_next_attempt_by_the_delay_of_the_expired_attempt()
    {
        var job = NewJob();
        AssertApplied(job.Fail(Lease(job), FailureKind.Retryable, _ioError, Now, Retry, NoJitter));
        Now = job.AvailableAt;
        Lease(job);
        Now += LeaseDuration + TimeSpan.FromSeconds(2);

        AssertApplied(job.ExpireLease(Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(Now + TimeSpan.FromSeconds(10), job.AvailableAt);
    }

    [Theory]
    [InlineData(FailureKind.Fatal, 3)]
    [InlineData(FailureKind.Retryable, 1)]
    public void A_job_that_does_not_go_back_to_the_queue_gets_no_delay(FailureKind kind, int maxAttempts)
    {
        var job = NewJob(maxAttempts);
        var submittedAt = Now;
        var leaseId = Lease(job);
        Now += TimeSpan.FromSeconds(3);

        AssertApplied(job.Fail(leaseId, kind, _ioError, Now, Retry, NoJitter));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(submittedAt, job.AvailableAt);
        Assert.Equal(Now, job.FinishedAt);
    }

    [Fact]
    public void A_job_cancelled_after_a_failure_or_an_expired_lease_gets_no_delay()
    {
        var failed = NewJob();
        var expired = NewJob();
        var submittedAt = Now;
        var leaseId = Lease(failed);
        Lease(expired);
        AssertApplied(failed.RequestCancel(Now));
        AssertApplied(expired.RequestCancel(Now));
        Now += LeaseDuration;

        AssertApplied(expired.ExpireLease(Now, Retry, NoJitter));
        Now -= TimeSpan.FromSeconds(1);
        AssertApplied(failed.Fail(leaseId, FailureKind.Retryable, _ioError, Now, Retry, NoJitter));

        Assert.All([failed, expired], job =>
        {
            Assert.Equal(JobStatus.Cancelled, job.Status);
            Assert.Equal(submittedAt, job.AvailableAt);
        });
    }
}
