using System.Text.Json;
using Forge.Api.Tests.Jobs;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Workers;

/// <summary><c>CompleteJob</c> (F011) through a .NET gRPC client, against PostgreSQL, with a manual clock.</summary>
public sealed class CompleteJobTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private const string Result = """{ "output": "artifact://out", "rows": 42, "columns": ["id", "name"], "valid": true, "note": null }""";

    private readonly WorkerProtocolHarness _harness = new(factory);

    private WorkerTestClient Client => _harness.Client;

    private ManualClock Clock => _harness.Clock;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task Completing_under_the_current_lease_makes_the_job_and_its_attempt_succeed_with_the_result()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        Clock.Advance(TimeSpan.FromSeconds(5));

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId, Result = Struct.Parser.ParseJson(Result) });

        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(Clock.UtcNow, job.FinishedAt);
        Assert.Null(job.CurrentLease);
        Assert.Null(job.LastError);
        Assert.True(JsonEquals(Result, job.Result!.Value.GetRawText()), job.Result.Value.GetRawText());
        var attempt = Assert.Single(job.Attempts);
        Assert.Equal(AttemptOutcome.Succeeded, attempt.Outcome);
        Assert.Equal(Clock.UtcNow, attempt.FinishedAt);
        Assert.Null(attempt.Error);
    }

    [Fact]
    public async Task Without_result_the_job_succeeds_with_an_empty_object()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId });

        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.True(JsonEquals("{}", job.Result!.Value.GetRawText()));
    }

    [Fact]
    public async Task Completing_twice_with_the_same_lease_succeeds_twice_with_a_single_transition()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        var leasedVersion = await _harness.RowVersionAsync(leased.JobId);

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId, Result = Struct.Parser.ParseJson(Result) });
        var completed = await _harness.LoadJobAsync(leased.JobId);
        Clock.Advance(TimeSpan.FromSeconds(40));
        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId, Result = Struct.Parser.ParseJson("""{ "other": 1 }""") });

        var replayed = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(leasedVersion + 1, await _harness.RowVersionAsync(leased.JobId));
        Assert.Equal(JobStatus.Succeeded, replayed.Status);
        Assert.Equal(completed.FinishedAt, replayed.FinishedAt);
        Assert.True(JsonEquals(Result, replayed.Result!.Value.GetRawText()));
        Assert.Equal(completed.Attempts[0].FinishedAt, Assert.Single(replayed.Attempts).FinishedAt);
    }

    [Fact]
    public async Task Completing_under_an_obsolete_lease_is_a_failed_precondition_and_leaves_the_job_unchanged()
    {
        // The first attempt failed and the job was leased again: the first lease is obsolete.
        var (workerId, first) = await _harness.LeaseNewJobAsync();
        await Client.FailJobAsync(new FailJobRequest { LeaseId = first.LeaseId, Kind = FailureKind.Retryable, ErrorCode = "Timeout" });
        _harness.Clock.Advance(WorkerProtocolHarness.FirstRetryDelay);
        var second = await _harness.LeaseAsync(workerId);
        var before = await _harness.LoadJobAsync(second.JobId);
        var version = await _harness.RowVersionAsync(second.JobId);

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = first.LeaseId, Result = Struct.Parser.ParseJson(Result) }));

        Assert.Equal(StatusCode.FailedPrecondition, exception.StatusCode);
        Assert.Contains(first.LeaseId, exception.Status.Detail, StringComparison.Ordinal);
        var after = await _harness.LoadJobAsync(second.JobId);
        Assert.Equal(version, await _harness.RowVersionAsync(second.JobId));
        Assert.Equal(JobStatus.Running, after.Status);
        Assert.Equal(before.CurrentLease, after.CurrentLease);
        Assert.Null(after.Result);
        Assert.Equal([AttemptOutcome.Retryable, AttemptOutcome.Running], after.Attempts.Select(attempt => attempt.Outcome));
    }

    [Fact]
    public async Task Completing_under_an_expired_or_unknown_lease_is_a_failed_precondition()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        Clock.Advance(WorkerProtocolHarness.LeaseDuration);

        var expired = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId }));
        var unknown = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = Guid.CreateVersion7().ToString() }));

        Assert.Equal(StatusCode.FailedPrecondition, expired.StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, unknown.StatusCode);
        var job = await _harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal(AttemptOutcome.Running, Assert.Single(job.Attempts).Outcome);
    }

    [Fact]
    public async Task A_result_of_1_MiB_is_accepted_and_a_larger_one_refused_leaving_the_job_unchanged()
    {
        // {"data":"…"} written compactly: 11 bytes around the text.
        var (_, atLimit) = await _harness.LeaseNewJobAsync();
        var (_, overLimit) = await _harness.LeaseNewJobAsync();

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = atLimit.LeaseId, Result = Data((1024 * 1024) - 11) });
        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = overLimit.LeaseId, Result = Data((1024 * 1024) - 10) }));

        Assert.Equal(JobStatus.Succeeded, (await _harness.LoadJobAsync(atLimit.JobId)).Status);
        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("result: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Contains("artifact", exception.Status.Detail, StringComparison.Ordinal);
        var job = await _harness.LoadJobAsync(overLimit.JobId);
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Null(job.Result);
    }

    [Fact]
    public async Task A_malformed_lease_id_is_an_invalid_argument()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = "lease-1" }));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("lease_id: ", exception.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_result_with_a_value_without_kind_is_an_invalid_argument()
    {
        var (_, leased) = await _harness.LeaseNewJobAsync();
        var result = new Struct();
        result.Fields.Add("ratio", new Value());

        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId, Result = result }));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("result: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Equal(JobStatus.Running, (await _harness.LoadJobAsync(leased.JobId)).Status);
    }

    private static Struct Data(int length)
    {
        var result = new Struct();
        result.Fields.Add("data", Value.ForString(new string('x', length)));
        return result;
    }

    private static bool JsonEquals(string expected, string actual) =>
        JsonElement.DeepEquals(JobTestData.Json(expected), JobTestData.Json(actual));
}
