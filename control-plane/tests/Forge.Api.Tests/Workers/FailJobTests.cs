using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Grpc.Core;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Workers;

/// <summary><c>FailJob</c> (F011) through a .NET gRPC client, against PostgreSQL, with a manual clock.</summary>
public sealed class FailJobTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private readonly WorkerProtocolHarness _harness = new(factory);

    private WorkerTestClient Client => _harness.Client;

    private ManualClock Clock => _harness.Clock;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task A_retryable_failure_of_the_last_attempt_fails_the_job_and_keeps_the_error()
    {
        var (workerId, first) = await _harness.LeaseNewJobAsync(maxAttempts: 2);
        await Client.FailJobAsync(Failure(first.LeaseId, FailureKind.Retryable, "Timeout", "The source did not answer."));
        var last = await _harness.LeaseAsync(workerId);
        Clock.Advance(TimeSpan.FromSeconds(3));

        await Client.FailJobAsync(Failure(last.LeaseId, FailureKind.Retryable, "Unavailable", "The target is unavailable."));

        var job = await _harness.LoadJobAsync(last.JobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(Clock.UtcNow, job.FinishedAt);
        Assert.Null(job.CurrentLease);
        Assert.Equal(new ExecutionError("Unavailable", "The target is unavailable."), job.LastError);
        Assert.Equal(2, job.AttemptCount);
        Assert.Collection(
            job.Attempts,
            attempt => Assert.Equal((AttemptOutcome.Retryable, new ExecutionError("Timeout", "The source did not answer.")), (attempt.Outcome, attempt.Error)),
            attempt => Assert.Equal((AttemptOutcome.Retryable, job.LastError), (attempt.Outcome, attempt.Error)));
    }

    [Fact]
    public async Task A_retryable_failure_with_attempts_left_queues_the_job_again_at_once()
    {
        var (workerId, first) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        Clock.Advance(TimeSpan.FromSeconds(3));

        await Client.FailJobAsync(Failure(first.LeaseId, FailureKind.Retryable, "Timeout", "The source did not answer."));

        var job = await _harness.LoadJobAsync(first.JobId);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal(Clock.UtcNow, job.AvailableAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.FinishedAt);
        Assert.Equal(new ExecutionError("Timeout", "The source did not answer."), job.LastError);
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Retryable, attempt.Outcome);
        Assert.Equal(Clock.UtcNow, attempt.FinishedAt);

        var second = await _harness.LeaseAsync(workerId);
        Assert.Equal(first.JobId, second.JobId);
        Assert.Equal(2u, second.Attempt);
    }

    [Fact]
    public async Task A_fatal_failure_fails_the_job_even_with_attempts_left()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 3);

        await Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Fatal, "InvalidPayload", "The column 'id' does not exist."));

        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(new ExecutionError("InvalidPayload", "The column 'id' does not exist."), job.LastError);
        Assert.Equal(AttemptOutcome.Fatal, Assert.Single(job.Attempts).Outcome);
    }

    [Fact]
    public async Task Failing_twice_with_the_same_lease_and_kind_succeeds_twice_with_a_single_transition()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        var leasedVersion = await _harness.RowVersionAsync(leased.JobId);

        await Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Retryable, "Timeout"));
        Clock.Advance(TimeSpan.FromSeconds(5));
        await Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Retryable, "Other"));
        var otherKind = await Assert.ThrowsAsync<RpcException>(() =>
            Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Fatal, "Timeout")));

        Assert.Equal(StatusCode.FailedPrecondition, otherKind.StatusCode);
        Assert.Equal(leasedVersion + 1, await _harness.RowVersionAsync(leased.JobId));
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal("Timeout", job.LastError!.Code);
        Assert.Equal(Clock.UtcNow - TimeSpan.FromSeconds(5), job.AvailableAt);
    }

    [Fact]
    public async Task Failing_under_an_obsolete_or_expired_lease_is_a_failed_precondition_and_leaves_the_job_unchanged()
    {
        var (workerId, first) = await _harness.LeaseNewJobAsync(maxAttempts: 3);
        await Client.FailJobAsync(Failure(first.LeaseId, FailureKind.Retryable, "Timeout"));
        var second = await _harness.LeaseAsync(workerId);
        var version = await _harness.RowVersionAsync(second.JobId);

        var obsolete = await Assert.ThrowsAsync<RpcException>(() =>
            Client.FailJobAsync(Failure(first.LeaseId, FailureKind.Fatal, "Late")));
        Clock.Advance(WorkerProtocolHarness.LeaseDuration);
        var expired = await Assert.ThrowsAsync<RpcException>(() =>
            Client.FailJobAsync(Failure(second.LeaseId, FailureKind.Fatal, "Late")));

        Assert.Equal(StatusCode.FailedPrecondition, obsolete.StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, expired.StatusCode);
        Assert.Equal(version, await _harness.RowVersionAsync(second.JobId));
        var job = await _harness.LoadJobAsync(second.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal("Timeout", job.LastError!.Code);
    }

    [Fact]
    public async Task Confirming_a_cancellation_that_was_not_requested_is_a_failed_precondition()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Cancelled, "Cancelled")));

        Assert.Equal(StatusCode.FailedPrecondition, exception.StatusCode);
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(AttemptOutcome.Running, Assert.Single(job.Attempts).Outcome);
    }

    [Fact]
    public async Task All_the_invalid_fields_are_reported_together()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.FailJobAsync(new FailJobRequest { LeaseId = "lease-1", Kind = FailureKind.Unspecified, ErrorCode = " " }));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("lease_id: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("kind: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("error_code: ", exception.Status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(129)]
    public async Task The_error_code_has_1_to_128_characters(int length)
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        // -1: a valid code but a kind unknown to the contract.
        var request = length < 0
            ? Failure(leased.LeaseId, (FailureKind)42, "Crash")
            : Failure(leased.LeaseId, FailureKind.Fatal, new string('E', length));

        var exception = await Assert.ThrowsAsync<RpcException>(() => Client.FailJobAsync(request));
        await Client.FailJobAsync(Failure(leased.LeaseId, FailureKind.Fatal, new string('E', 128)));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains(length < 0 ? "kind: " : "error_code: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(128, (await _harness.LoadJobAsync(leased.JobId)).LastError!.Code.Length);
    }

    [Fact]
    public async Task A_long_error_message_is_cut_to_4096_characters_without_splitting_a_character()
    {
        var (_, plain) = await _harness.LeaseNewJobAsync();
        var (_, surrogate) = await _harness.LeaseNewJobAsync();

        await Client.FailJobAsync(Failure(plain.LeaseId, FailureKind.Fatal, "Crash", new string('m', 5000)));
        await Client.FailJobAsync(Failure(surrogate.LeaseId, FailureKind.Fatal, "Crash", new string('m', 4095) + "😀" + "tail"));

        Assert.Equal(new string('m', 4096), (await _harness.LoadJobAsync(plain.JobId)).LastError!.Message);
        Assert.Equal(new string('m', 4095), (await _harness.LoadJobAsync(surrogate.JobId)).LastError!.Message);
    }

    private static FailJobRequest Failure(string leaseId, FailureKind kind, string errorCode, string errorMessage = "") =>
        new() { LeaseId = leaseId, Kind = kind, ErrorCode = errorCode, ErrorMessage = errorMessage };
}
