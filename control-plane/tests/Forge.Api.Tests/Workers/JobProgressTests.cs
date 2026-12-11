using System.Net.Http.Json;
using System.Text.Json;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using FailureKind = Forge.Contracts.V1.FailureKind;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// Progress of a job (F021): reported by the worker in its heartbeat, recorded on the job and exposed by
/// <c>GET /api/v1/jobs/{id}</c>; against PostgreSQL, with a manual clock.
/// </summary>
public sealed class JobProgressTests(ForgeApiDatabaseFactory factory) : IAsyncDisposable
{
    private readonly WorkerProtocolHarness _harness = new(factory);

    private WorkerTestClient Client => _harness.Client;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    [Fact]
    public async Task The_progress_of_a_heartbeat_is_exposed_with_the_time_of_the_heartbeat()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        Assert.Equal(JsonValueKind.Null, (await GetJobAsync(leased.JobId)).GetProperty("progress").ValueKind);
        _harness.Clock.Advance(TimeSpan.FromSeconds(10));
        var heartbeatAt = _harness.Clock.UtcNow;

        var response = await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.42f, "step 2"));

        Assert.Empty(response.Lost);
        var progress = (await GetJobAsync(leased.JobId)).GetProperty("progress");
        Assert.Equal(["message", "updatedAt", "value"], progress.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(0.42f, progress.GetProperty("value").GetSingle());
        Assert.Equal("0.42", progress.GetProperty("value").GetRawText());
        Assert.Equal("step 2", progress.GetProperty("message").GetString());
        Assert.Equal(heartbeatAt, progress.GetProperty("updatedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_heartbeat_without_progress_leaves_the_last_one_unchanged()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.3f, "step 1"));
        var reportedAt = _harness.Clock.UtcNow;

        _harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await Client.HeartbeatAsync(workerId, leased.LeaseId);
        _harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.6f));

        var progress = (await _harness.LoadJobAsync(leased.JobId)).Progress!;
        Assert.Equal((0.6f, "step 1", reportedAt + TimeSpan.FromSeconds(20)), (progress.Value, progress.Message, progress.UpdatedAt));
    }

    [Fact]
    public async Task An_invalid_progress_never_fails_the_heartbeat_and_is_normalized()
    {
        var jobType = WorkerProtocolHarness.NewJobType();
        var workerId = await _harness.RegisterAsync(jobType);
        var leases = new List<LeasedJob>();
        for (var i = 0; i < 4; i++)
        {
            await _harness.SubmitAsync(jobType);
            leases.Add(await _harness.LeaseAsync(workerId));
        }

        await HeartbeatAsync(workerId, Report(leases[2].LeaseId, 0.25f, "before"));
        _harness.Clock.Advance(TimeSpan.FromSeconds(10));

        var response = await HeartbeatAsync(
            workerId,
            Report(leases[0].LeaseId, 1.5f),
            Report(leases[1].LeaseId, -0.2f),
            Report(leases[2].LeaseId, float.NaN),
            Report(leases[3].LeaseId, message: new string('x', 600)));

        Assert.Empty(response.Lost);
        Assert.Equal(_harness.Clock.UtcNow + WorkerProtocolHarness.LeaseDuration, response.ExtendedUntil.ToDateTimeOffset());
        Assert.Equal(1f, (await _harness.LoadJobAsync(leases[0].JobId)).Progress!.Value);
        Assert.Equal(0f, (await _harness.LoadJobAsync(leases[1].JobId)).Progress!.Value);
        var unchanged = (await _harness.LoadJobAsync(leases[2].JobId)).Progress!;
        Assert.Equal((0.25f, "before"), (unchanged.Value, unchanged.Message));
        Assert.Equal(_harness.Clock.UtcNow - TimeSpan.FromSeconds(10), unchanged.UpdatedAt);
        Assert.Equal(new string('x', Progress.MaxMessageLength), (await _harness.LoadJobAsync(leases[3].JobId)).Progress!.Message);
    }

    [Fact]
    public async Task The_progress_of_a_lost_lease_is_not_recorded()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        var otherWorkerId = await _harness.RegisterAsync(WorkerProtocolHarness.NewJobType());
        _harness.Clock.Advance(WorkerProtocolHarness.LeaseDuration);

        var expired = await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.5f, "late"));
        var foreign = await HeartbeatAsync(otherWorkerId, Report(leased.LeaseId, 0.6f, "foreign"));

        Assert.Equal([leased.LeaseId], expired.Lost);
        Assert.Equal([leased.LeaseId], foreign.Lost);
        Assert.Null((await _harness.LoadJobAsync(leased.JobId)).Progress);
    }

    [Fact]
    public async Task A_job_queued_again_then_leased_again_has_no_progress_until_its_new_attempt_reports_one()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.8f, "attempt 1"));
        await Client.FailJobAsync(new FailJobRequest
        {
            LeaseId = leased.LeaseId,
            Kind = FailureKind.Retryable,
            ErrorCode = "network_error",
            ErrorMessage = "Connection reset.",
        });

        // Queued again: the last attempt's progress is still shown.
        Assert.Equal("attempt 1", (await GetJobAsync(leased.JobId)).GetProperty("progress").GetProperty("message").GetString());

        _harness.Clock.Advance(WorkerProtocolHarness.FirstRetryDelay);
        var second = await _harness.LeaseAsync(workerId);
        Assert.Equal(leased.JobId, second.JobId);
        Assert.Equal(JsonValueKind.Null, (await GetJobAsync(leased.JobId)).GetProperty("progress").ValueKind);

        await Client.HeartbeatAsync(workerId, second.LeaseId);
        Assert.Equal(JsonValueKind.Null, (await GetJobAsync(leased.JobId)).GetProperty("progress").ValueKind);

        await HeartbeatAsync(workerId, Report(second.LeaseId, 0.1f));
        var progress = (await GetJobAsync(leased.JobId)).GetProperty("progress");
        Assert.Equal(0.1f, progress.GetProperty("value").GetSingle());
        Assert.Equal(JsonValueKind.Null, progress.GetProperty("message").ValueKind);
    }

    [Fact]
    public async Task The_last_progress_of_a_succeeded_job_stays_visible()
    {
        var (workerId, leased) = await _harness.LeaseNewJobAsync();
        await HeartbeatAsync(workerId, Report(leased.LeaseId, 0.95f, "almost done"));
        var reportedAt = _harness.Clock.UtcNow;
        _harness.Clock.Advance(TimeSpan.FromSeconds(3));

        await Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId });

        var body = await GetJobAsync(leased.JobId);
        Assert.Equal("Succeeded", body.GetProperty("status").GetString());
        var progress = body.GetProperty("progress");
        Assert.Equal(0.95f, progress.GetProperty("value").GetSingle());
        Assert.Equal("almost done", progress.GetProperty("message").GetString());
        Assert.Equal(reportedAt, progress.GetProperty("updatedAt").GetDateTimeOffset());
    }

    private static LeaseProgress Report(string leaseId, float? progress = null, string? message = null)
    {
        var report = new LeaseProgress { LeaseId = leaseId };
        if (progress is { } value)
        {
            report.Progress = value;
        }

        if (message is not null)
        {
            report.Message = message;
        }

        return report;
    }

    private Task<HeartbeatResponse> HeartbeatAsync(string workerId, params LeaseProgress[] leases)
    {
        var request = new HeartbeatRequest { WorkerId = workerId };
        request.Leases.Add(leases);
        return Client.HeartbeatAsync(request);
    }

    private async Task<JsonElement> GetJobAsync(string jobId)
    {
        using var http = _harness.CreateHttpClient();
        return await http.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs/{jobId}", UriKind.Relative), TestContext.Current.CancellationToken);
    }
}
