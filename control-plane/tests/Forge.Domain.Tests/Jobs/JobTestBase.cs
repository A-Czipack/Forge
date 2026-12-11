using System.Text.Json;
using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Shared fixtures and assertions for the tests of the <see cref="Job"/> aggregate.</summary>
public abstract class JobTestBase
{
    protected const string WorkerId = "worker-1";

    protected const string ClientId = "client-1";

    protected static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    protected static readonly JobType CsvTransform = JobType.Parse("csv.transform");

    /// <summary>The default retry policy: 5 s doubled after each attempt, capped at 5 min, ±20 % of jitter.</summary>
    protected static readonly RetryPolicy Retry = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2);

    /// <summary>The draw that gives a retry delay without jitter.</summary>
    protected const double NoJitter = 0.5;

    /// <summary>Current time of the test, in UTC; advance it with <c>Now += …</c>.</summary>
    protected DateTimeOffset Now { get; set; } = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    protected static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    protected Job NewJob(int maxAttempts = 3) =>
        Job.Submit(CsvTransform, Json("""{ "input": "artifact://in" }"""), maxAttempts, timeout: null, labels: null, ClientId, idempotencyKey: null, Now);

    /// <summary>Leases a queued job to <see cref="WorkerId"/> and returns the new lease id.</summary>
    protected LeaseId Lease(Job job, string workerId = WorkerId)
    {
        AssertApplied(job.Lease(workerId, Now, LeaseDuration));
        return job.CurrentLease!.Id;
    }

    /// <summary>A job in the given status, built through the domain transitions only.</summary>
    protected Job JobIn(JobStatus status)
    {
        var job = NewJob();
        if (status == JobStatus.Queued)
        {
            return job;
        }

        if (status == JobStatus.Cancelled)
        {
            AssertApplied(job.RequestCancel(Now));
            return job;
        }

        var leaseId = Lease(job);
        var result = status switch
        {
            JobStatus.Running => TransitionResult.Applied,
            JobStatus.Succeeded => job.Complete(leaseId, Json("""{ "output": "artifact://out" }"""), Now),
            JobStatus.Failed => job.Fail(leaseId, FailureKind.Fatal, new ExecutionError("InvalidPayload", "Bad column."), Now, Retry, NoJitter),
            _ => throw new ArgumentOutOfRangeException(nameof(status)),
        };
        AssertApplied(result);
        Assert.Equal(status, job.Status);
        return job;
    }

    protected static void AssertApplied(TransitionResult result)
    {
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.False(result.IsReplay);
    }

    protected static void AssertReplayed(TransitionResult result)
    {
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(result.IsReplay);
    }

    protected static void AssertRejected(TransitionResult result, DomainErrorCode expected)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.Error!.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Message));
    }

    /// <summary>Observable state of a job, compared by value to prove a rejected call had no effect.</summary>
    protected static string Snapshot(Job job) =>
        string.Join(
            " | ",
            job.Status,
            job.AttemptCount,
            job.CurrentLease,
            job.CancelRequested,
            job.Result?.GetRawText(),
            job.LastError,
            job.StartedAt,
            job.FinishedAt,
            job.AvailableAt,
            job.Progress,
            string.Join(", ", job.Attempts));
}
