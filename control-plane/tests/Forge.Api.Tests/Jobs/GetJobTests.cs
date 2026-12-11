using System.Net;
using System.Text.Json;
using Forge.Domain.Jobs;
using static Forge.Api.Tests.Jobs.JobTestData;

namespace Forge.Api.Tests.Jobs;

/// <summary><c>GET /api/v1/jobs/{id}</c> (F007), against PostgreSQL: the detail of a job in each status.</summary>
public sealed class GetJobTests(ForgeApiDatabaseFactory factory)
{
    private static readonly string[] _fields =
    [
        "attemptCount", "attempts", "availableAt", "cancelRequested", "createdAt", "error", "finishedAt", "id", "labels",
        "maxAttempts", "payload", "progress", "result", "retryOf", "startedAt", "status", "timeoutSeconds", "type",
    ];

    private static readonly string[] _attemptFields = ["error", "finishedAt", "number", "outcome", "startedAt", "workerId"];

    // Without jitter: 5 s before attempt 2.
    private static readonly RetryPolicy _retry = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0);

    private readonly JobTestData _data = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_queued_job_has_its_submission_and_no_attempt()
    {
        var job = NewJob(labels: new Dictionary<string, string> { ["tenant"] = "billing" });
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        AssertSubmission(job, body);
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.Equal(job.CreatedAt, body.GetProperty("availableAt").GetDateTimeOffset());
        Assert.Equal(0, body.GetProperty("attemptCount").GetInt32());
        Assert.False(body.GetProperty("cancelRequested").GetBoolean());
        AssertNull(body, "startedAt", "finishedAt", "result", "error", "retryOf", "progress");
        Assert.Empty(body.GetProperty("attempts").EnumerateArray());
        Assert.Equal("billing", body.GetProperty("labels").GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task A_running_job_has_its_running_attempt()
    {
        var job = NewJob();
        var startedAt = job.CreatedAt.AddSeconds(1);
        Apply(job.Lease(WorkerId, startedAt, LeaseDuration));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        AssertSubmission(job, body);
        Assert.Equal("Running", body.GetProperty("status").GetString());
        Assert.Equal(1, body.GetProperty("attemptCount").GetInt32());
        Assert.Equal(startedAt, body.GetProperty("startedAt").GetDateTimeOffset());
        AssertNull(body, "availableAt", "finishedAt", "result", "error");
        var attempt = Assert.Single(body.GetProperty("attempts").EnumerateArray());
        AssertAttempt(attempt, 1, "Running", startedAt, finishedAt: null);
        AssertNull(attempt, "error");
    }

    [Fact]
    public async Task A_succeeded_job_has_its_result()
    {
        var job = NewJob();
        var startedAt = job.CreatedAt.AddSeconds(1);
        var finishedAt = startedAt.AddSeconds(2);
        Apply(job.Lease(WorkerId, startedAt, LeaseDuration));
        Apply(job.Complete(job.CurrentLease!.Id, Json("""{ "output": "artifact://out", "rows": 3 }"""), finishedAt));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        AssertSubmission(job, body);
        Assert.Equal("Succeeded", body.GetProperty("status").GetString());
        Assert.Equal(startedAt, body.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(finishedAt, body.GetProperty("finishedAt").GetDateTimeOffset());
        Assert.True(JsonElement.DeepEquals(Json("""{ "output": "artifact://out", "rows": 3 }"""), body.GetProperty("result")));
        AssertNull(body, "availableAt", "error");
        var attempt = Assert.Single(body.GetProperty("attempts").EnumerateArray());
        AssertAttempt(attempt, 1, "Succeeded", startedAt, finishedAt);
        AssertNull(attempt, "error");
    }

    [Fact]
    public async Task A_failed_job_has_its_error_and_every_attempt()
    {
        var job = NewJob(maxAttempts: 2);
        var first = job.CreatedAt.AddSeconds(1);
        var second = first.AddSeconds(10);
        var finishedAt = second.AddSeconds(1);
        Apply(job.Lease(WorkerId, first, LeaseDuration));
        Apply(job.Fail(job.CurrentLease!.Id, FailureKind.Retryable, new ExecutionError("Timeout", "Storage did not answer."), first.AddSeconds(1), _retry, 0.5));
        Apply(job.Lease(WorkerId, second, LeaseDuration));
        Apply(job.Fail(job.CurrentLease!.Id, FailureKind.Fatal, new ExecutionError("InvalidPayload", "Unknown column 'x'."), finishedAt, _retry, 0.5));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        AssertSubmission(job, body);
        Assert.Equal("Failed", body.GetProperty("status").GetString());
        Assert.Equal(2, body.GetProperty("attemptCount").GetInt32());
        Assert.Equal(first, body.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(finishedAt, body.GetProperty("finishedAt").GetDateTimeOffset());
        AssertNull(body, "availableAt", "result");
        AssertError(body.GetProperty("error"), "InvalidPayload", "Unknown column 'x'.");
        var attempts = body.GetProperty("attempts").EnumerateArray().ToList();
        Assert.Equal(2, attempts.Count);
        AssertAttempt(attempts[0], 1, "Retryable", first, first.AddSeconds(1));
        AssertError(attempts[0].GetProperty("error"), "Timeout", "Storage did not answer.");
        AssertAttempt(attempts[1], 2, "Fatal", second, finishedAt);
        AssertError(attempts[1].GetProperty("error"), "InvalidPayload", "Unknown column 'x'.");
    }

    [Fact]
    public async Task A_job_queued_again_after_a_failure_has_no_error_but_its_failed_attempt_and_its_next_attempt_time()
    {
        var job = NewJob();
        var startedAt = job.CreatedAt.AddSeconds(1);
        Apply(job.Lease(WorkerId, startedAt, LeaseDuration));
        Apply(job.Fail(job.CurrentLease!.Id, FailureKind.Retryable, new ExecutionError("Timeout", "Storage did not answer."), startedAt.AddSeconds(1), _retry, 0.5));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.Equal(1, body.GetProperty("attemptCount").GetInt32());
        Assert.Equal(startedAt.AddSeconds(6), body.GetProperty("availableAt").GetDateTimeOffset());
        Assert.Equal(startedAt, body.GetProperty("startedAt").GetDateTimeOffset());
        AssertNull(body, "finishedAt", "result", "error");
        var attempt = Assert.Single(body.GetProperty("attempts").EnumerateArray());
        AssertAttempt(attempt, 1, "Retryable", startedAt, startedAt.AddSeconds(1));
        AssertError(attempt.GetProperty("error"), "Timeout", "Storage did not answer.");
    }

    [Fact]
    public async Task A_job_cancelled_in_the_queue_is_finished_without_attempt()
    {
        var job = NewJob();
        var cancelledAt = job.CreatedAt.AddSeconds(1);
        Apply(job.RequestCancel(cancelledAt));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        AssertSubmission(job, body);
        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        Assert.Equal(cancelledAt, body.GetProperty("finishedAt").GetDateTimeOffset());
        AssertNull(body, "availableAt", "startedAt", "result", "error");
        Assert.Empty(body.GetProperty("attempts").EnumerateArray());
    }

    [Fact]
    public async Task A_running_job_whose_cancellation_was_requested_says_so()
    {
        var job = NewJob();
        Apply(job.Lease(WorkerId, job.CreatedAt.AddSeconds(1), LeaseDuration));
        Apply(job.RequestCancel(job.CreatedAt.AddSeconds(2)));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        Assert.Equal("Running", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("cancelRequested").GetBoolean());
    }

    [Fact]
    public async Task A_job_cancelled_by_its_worker_has_its_cancelled_attempt()
    {
        var job = NewJob();
        var startedAt = job.CreatedAt.AddSeconds(1);
        var finishedAt = startedAt.AddSeconds(2);
        Apply(job.Lease(WorkerId, startedAt, LeaseDuration));
        Apply(job.RequestCancel(startedAt.AddSeconds(1)));
        Apply(job.Fail(job.CurrentLease!.Id, FailureKind.Cancelled, new ExecutionError("Cancelled", "Stopped on request."), finishedAt, _retry, 0.5));
        await _data.SaveAsync(job);

        var body = await GetOkAsync(job.Id);

        Assert.Equal("Cancelled", body.GetProperty("status").GetString());
        Assert.Equal(finishedAt, body.GetProperty("finishedAt").GetDateTimeOffset());
        AssertNull(body, "result", "error");
        var attempt = Assert.Single(body.GetProperty("attempts").EnumerateArray());
        AssertAttempt(attempt, 1, "Cancelled", startedAt, finishedAt);
        AssertError(attempt.GetProperty("error"), "Cancelled", "Stopped on request.");
    }

    [Fact]
    public async Task A_submitted_job_reads_back_with_the_creation_time_of_its_submission()
    {
        using var client = factory.CreateClient();
        using var submitted = await client.PostAsync(
            new Uri("/api/v1/jobs", UriKind.Relative),
            new StringContent("""{ "type": "csv.transform", "payload": { "input": "artifact://in" } }""", System.Text.Encoding.UTF8, "application/json"),
            _cancellationToken);
        var submission = Json(await submitted.Content.ReadAsStringAsync(_cancellationToken));

        using var response = await client.GetAsync(submitted.Headers.Location, _cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = Json(await response.Content.ReadAsStringAsync(_cancellationToken));
        Assert.Equal(submission.GetProperty("id").GetGuid(), body.GetProperty("id").GetGuid());
        Assert.Equal(submission.GetProperty("createdAt").GetDateTimeOffset(), body.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(3, body.GetProperty("maxAttempts").GetInt32());
        Assert.Equal(600, body.GetProperty("timeoutSeconds").GetInt32());
        AssertNull(body, "labels");
    }

    [Theory]
    [InlineData("0195c3a0-0000-7000-8000-000000000000")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public async Task An_unknown_job_is_404(string id)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), _cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private async Task<JsonElement> GetOkAsync(JobId id)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = Json(await response.Content.ReadAsStringAsync(_cancellationToken));
        Assert.Equal(_fields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        foreach (var attempt in body.GetProperty("attempts").EnumerateArray())
        {
            Assert.Equal(_attemptFields, attempt.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }

        return body;
    }

    private static void AssertSubmission(Job job, JsonElement body)
    {
        Assert.Equal(job.Id.Value, body.GetProperty("id").GetGuid());
        Assert.Equal(job.Type.Value, body.GetProperty("type").GetString());
        Assert.True(JsonElement.DeepEquals(job.Payload, body.GetProperty("payload")), body.GetProperty("payload").GetRawText());
        Assert.Equal(job.MaxAttempts, body.GetProperty("maxAttempts").GetInt32());
        Assert.Equal(600, body.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(job.CreatedAt, body.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(TimeSpan.Zero, body.GetProperty("createdAt").GetDateTimeOffset().Offset);
    }

    private static void AssertAttempt(JsonElement attempt, int number, string outcome, DateTimeOffset startedAt, DateTimeOffset? finishedAt)
    {
        Assert.Equal(number, attempt.GetProperty("number").GetInt32());
        Assert.Equal(WorkerId, attempt.GetProperty("workerId").GetString());
        Assert.Equal(outcome, attempt.GetProperty("outcome").GetString());
        Assert.Equal(startedAt, attempt.GetProperty("startedAt").GetDateTimeOffset());
        if (finishedAt is null)
        {
            AssertNull(attempt, "finishedAt");
        }
        else
        {
            Assert.Equal(finishedAt, attempt.GetProperty("finishedAt").GetDateTimeOffset());
        }
    }

    private static void AssertError(JsonElement error, string code, string message)
    {
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(message, error.GetProperty("message").GetString());
    }

    private static void AssertNull(JsonElement body, params string[] fields)
    {
        foreach (var field in fields)
        {
            Assert.True(body.GetProperty(field).ValueKind == JsonValueKind.Null, $"{field} is {body.GetProperty(field).GetRawText()}");
        }
    }
}
