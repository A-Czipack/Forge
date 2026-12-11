using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Forge.Api.Jobs;
using Forge.Api.Tests.Workers;
using Forge.Application;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Forge.Api.Tests.Jobs.JobTestData;

namespace Forge.Api.Tests.Jobs;

/// <summary>
/// <c>POST /api/v1/jobs/{id}/retry</c> (F018), against PostgreSQL: a Failed job is retried as a new job linked to it,
/// validated against the current catalogue (the types of <see cref="TestJobTypes"/>). The failed jobs are stored straight
/// through the domain, so that a test can give them values the catalogue no longer accepts.
/// </summary>
public sealed class RetryJobTests(ForgeApiDatabaseFactory factory)
{
    private const string CsvTransform = "csv.transform";

    private static readonly RetryPolicy _retry = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0);

    private readonly JobTestData _data = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Retrying_a_failed_job_without_body_queues_a_copy_linked_to_it_and_leaves_it_unchanged()
    {
        var original = Failed(
            CsvTransform,
            maxAttempts: 2,
            timeout: TimeSpan.FromMinutes(7),
            labels: new Dictionary<string, string> { ["tenant"] = "billing" });
        await _data.SaveAsync(original);
        var rowVersion = await RowVersionAsync(original.Id);
        var before = DateTimeOffset.UtcNow;

        using var response = await RetryAsync(original.Id.Value);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await ReadJsonAsync(response);
        Assert.Equal(["createdAt", "id", "status"], body.EnumerateObject().Select(property => property.Name).Order());
        var id = body.GetProperty("id").GetGuid();
        Assert.NotEqual(original.Id.Value, id);
        Assert.Equal(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), response.Headers.Location);
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.InRange(body.GetProperty("createdAt").GetDateTimeOffset(), before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));

        var retry = await LoadAsync(id);
        Assert.Equal(JobStatus.Queued, retry.Status);
        Assert.Equal(original.Id, retry.RetryOf);
        Assert.Equal(original.Type, retry.Type);
        Assert.True(JsonElement.DeepEquals(original.Payload, retry.Payload), retry.Payload.GetRawText());
        Assert.Equal(original.Labels, retry.Labels);
        Assert.Equal(original.Timeout, retry.Timeout);
        Assert.Equal(2, retry.MaxAttempts);
        Assert.Equal(original.ClientId, retry.ClientId);
        Assert.Null(retry.IdempotencyKey);
        Assert.Equal(0, retry.AttemptCount);
        Assert.Null(retry.LastError);

        var stored = await LoadAsync(original.Id.Value);
        Assert.Equal(JobStatus.Failed, stored.Status);
        Assert.Equal(original.FinishedAt, stored.FinishedAt);
        Assert.Equal(original.LastError, stored.LastError);
        Assert.Null(stored.RetryOf);
        Assert.Equal(rowVersion, await RowVersionAsync(original.Id));

        Assert.Equal(original.Id.Value, (await GetJobAsync(id)).GetProperty("retryOf").GetGuid());
        Assert.Equal(JsonValueKind.Null, (await GetJobAsync(original.Id.Value)).GetProperty("retryOf").ValueKind);
    }

    [Fact]
    public async Task A_retry_run_by_a_worker_to_success_is_listed_by_the_retry_of_its_failed_job()
    {
        await using var harness = new WorkerProtocolHarness(factory);
        var workerId = await harness.RegisterAsync(TestJobTypes.Retried);
        var original = await harness.SubmitAsync(TestJobTypes.Retried, maxAttempts: 1);
        var failed = await harness.LeaseAsync(workerId);
        await harness.Client.FailJobAsync(new FailJobRequest
        {
            LeaseId = failed.LeaseId,
            Kind = Forge.Contracts.V1.FailureKind.Retryable,
            ErrorCode = "Unavailable",
            ErrorMessage = "The target is unavailable.",
        });
        Assert.Equal(JobStatus.Failed, (await harness.LoadJobAsync(failed.JobId)).Status);
        using var http = harness.CreateHttpClient();
        harness.Clock.Advance(TimeSpan.FromMinutes(1));

        using var response = await http.PostAsync(new Uri($"/api/v1/jobs/{original.Id}/retry", UriKind.Relative), content: null, _cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
        var leased = await harness.LeaseAsync(workerId);
        await harness.Client.CompleteJobAsync(new CompleteJobRequest { LeaseId = leased.LeaseId });

        Assert.Equal(id.ToString(), leased.JobId);
        var retry = await harness.LoadJobAsync(leased.JobId);
        Assert.Equal(JobStatus.Succeeded, retry.Status);
        Assert.Equal(original.Id, retry.RetryOf);
        Assert.Equal(JobStatus.Failed, (await harness.LoadJobAsync(failed.JobId)).Status);
        var listed = await http.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs?retryOf={original.Id}", UriKind.Relative), _cancellationToken);
        var item = Assert.Single(listed.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal("Succeeded", item.GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_empty_body_or_a_null_max_attempts_keeps_the_max_attempts_of_the_failed_job()
    {
        var original = Failed(CsvTransform, maxAttempts: 4);
        await _data.SaveAsync(original);

        using var emptyObject = await RetryAsync(original.Id.Value, "{}");
        using var nullMaxAttempts = await RetryAsync(original.Id.Value, """{ "maxAttempts": null }""");
        using var emptyContent = await RetryAsync(original.Id.Value, string.Empty);

        foreach (var response in new[] { emptyObject, nullMaxAttempts, emptyContent })
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(4, (await LoadAsync((await ReadJsonAsync(response)).GetProperty("id").GetGuid())).MaxAttempts);
        }
    }

    [Theory]
    [InlineData(CsvTransform, 1)]
    [InlineData(CsvTransform, 10)]
    [InlineData(TestJobTypes.Bounded, 4)]
    public async Task The_body_sets_the_max_attempts_of_the_new_job_up_to_the_maximum_of_the_job_type(string type, int maxAttempts)
    {
        var original = Failed(type, maxAttempts: 2);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value, $$"""{ "maxAttempts": {{maxAttempts}} }""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(maxAttempts, (await LoadAsync((await ReadJsonAsync(response)).GetProperty("id").GetGuid())).MaxAttempts);
    }

    [Theory]
    [InlineData(CsvTransform, 0)]
    [InlineData(CsvTransform, 11)]
    [InlineData(TestJobTypes.Bounded, 5)]
    public async Task Max_attempts_out_of_the_bounds_of_the_job_type_returns_400_and_creates_no_job(string type, int maxAttempts)
    {
        var original = Failed(type, maxAttempts: 2);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value, $$"""{ "maxAttempts": {{maxAttempts}} }""");

        var problem = await AssertInvalidAsync(response, "maxAttempts");
        Assert.Equal(["maxAttempts"], problem.GetProperty("errors").EnumerateObject().Select(error => error.Name));
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task Max_attempts_of_the_failed_job_beyond_the_current_maximum_of_its_type_returns_400()
    {
        // Stored before the maximum of the type was lowered to 4.
        var original = Failed(TestJobTypes.Bounded, maxAttempts: 6);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value);

        await AssertInvalidAsync(response, "maxAttempts");
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task A_failed_job_without_timeout_is_retried_without_timeout_even_when_its_type_now_has_a_default()
    {
        var original = Failed(TestJobTypes.Bounded, maxAttempts: 2, timeout: null);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null((await LoadAsync((await ReadJsonAsync(response)).GetProperty("id").GetGuid())).Timeout);
    }

    public static TheoryData<JobStatus> NotFailedStatuses => [JobStatus.Queued, JobStatus.Running, JobStatus.Succeeded, JobStatus.Cancelled];

    [Theory]
    [MemberData(nameof(NotFailedStatuses))]
    public async Task Retrying_a_job_that_is_not_failed_returns_409_with_its_status_and_creates_no_job(JobStatus status)
    {
        var job = NewJob(CsvTransform);
        var now = job.CreatedAt.AddSeconds(1);
        switch (status)
        {
            case JobStatus.Running:
                Apply(job.Lease(WorkerId, now, LeaseDuration));
                break;
            case JobStatus.Succeeded:
                Apply(job.Lease(WorkerId, now, LeaseDuration));
                Apply(job.Complete(job.CurrentLease!.Id, Json("{}"), now));
                break;
            case JobStatus.Cancelled:
                Apply(job.RequestCancel(now));
                break;
        }

        Assert.Equal(status, job.Status);
        await _data.SaveAsync(job);
        var rowVersion = await RowVersionAsync(job.Id);

        using var response = await RetryAsync(job.Id.Value, key: NewKey());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal(status.ToString(), problem.GetProperty("currentStatus").GetString());
        Assert.Equal(0, await CountRetriesAsync(job.Id));
        Assert.Equal(rowVersion, await RowVersionAsync(job.Id));
    }

    [Fact]
    public async Task Retrying_a_failed_job_whose_type_left_the_catalogue_returns_400_unknown_job_type()
    {
        var original = Failed(NewJobType());
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value);

        var problem = await AssertInvalidAsync(response, "type");
        Assert.Equal("unknown_job_type", problem.GetProperty("code").GetString());
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task Retrying_a_failed_job_whose_payload_exceeds_the_current_maximum_of_its_type_returns_400()
    {
        // 100 bytes at most for the type now.
        var original = Failed(TestJobTypes.Bounded, payload: Json($$"""{ "data": "{{new string('x', 100)}}" }"""));
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value);

        var problem = await AssertInvalidAsync(response, "payload");
        Assert.False(problem.TryGetProperty("code", out _), problem.GetRawText());
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task The_same_retry_with_the_same_idempotency_key_returns_200_and_the_existing_job()
    {
        var original = Failed(CsvTransform, maxAttempts: 3);
        await _data.SaveAsync(original);
        var key = NewKey();
        using var first = await RetryAsync(original.Id.Value, key: key);
        var id = (await ReadJsonAsync(first)).GetProperty("id").GetGuid();

        // The same effective maxAttempts, given or not.
        using var replay = await RetryAsync(original.Id.Value, key: key);
        using var explicitReplay = await RetryAsync(original.Id.Value, """{ "maxAttempts": 3 }""", key);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        foreach (var response in new[] { replay, explicitReplay })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await ReadJsonAsync(response);
            Assert.Equal(id, body.GetProperty("id").GetGuid());
            Assert.Equal("Queued", body.GetProperty("status").GetString());
            Assert.Equal(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), response.Headers.Location);
        }

        Assert.Equal(1, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task The_same_idempotency_key_for_another_request_returns_409_with_the_job_that_used_it()
    {
        var original = Failed(CsvTransform, maxAttempts: 3);
        var other = Failed(CsvTransform, maxAttempts: 3);
        await _data.SaveAsync(original, other);
        var key = NewKey();
        using var first = await RetryAsync(original.Id.Value, key: key);
        var id = (await ReadJsonAsync(first)).GetProperty("id").GetGuid();

        using var otherMaxAttempts = await RetryAsync(original.Id.Value, """{ "maxAttempts": 4 }""", key);
        using var otherJob = await RetryAsync(other.Id.Value, key: key);
        using var submission = await SubmitAsync("""{ "type": "csv.transform", "payload": { "input": "artifact://in" }, "maxAttempts": 3, "timeoutSeconds": 600 }""", key);

        foreach (var response in new[] { otherMaxAttempts, otherJob, submission })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(id, (await ReadJsonAsync(response)).GetProperty("jobId").GetGuid());
        }

        Assert.Equal(1, await CountRetriesAsync(original.Id));
        Assert.Equal(0, await CountRetriesAsync(other.Id));
    }

    [Fact]
    public async Task A_submission_idempotency_key_reused_for_a_retry_returns_409()
    {
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);
        var key = NewKey();
        using var submission = await SubmitAsync("""{ "type": "csv.transform", "payload": { "input": "artifact://in" } }""", key);
        var id = (await ReadJsonAsync(submission)).GetProperty("id").GetGuid();

        using var retry = await RetryAsync(original.Id.Value, key: key);

        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal(id, (await ReadJsonAsync(retry)).GetProperty("jobId").GetGuid());
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task Without_idempotency_key_each_retry_creates_a_job_and_both_are_listed_by_retry_of()
    {
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);

        using var first = await RetryAsync(original.Id.Value);
        using var second = await RetryAsync(original.Id.Value);

        Guid[] ids = [(await ReadJsonAsync(first)).GetProperty("id").GetGuid(), (await ReadJsonAsync(second)).GetProperty("id").GetGuid()];
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.NotEqual(ids[0], ids[1]);
        var listed = (await ListAsync($"retryOf={original.Id}")).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid());
        Assert.Equal([ids[1], ids[0]], listed);
    }

    [Theory]
    [InlineData("3fa85f64-5717-4562-b3fc-2c963f66afa6")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public async Task Retrying_an_unknown_job_is_404(string id)
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(new Uri($"/api/v1/jobs/{id}/retry", UriKind.Relative), content: null, _cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    public static TheoryData<string, string> InvalidBodies => new()
    {
        { "[]", "body" },
        { "null", "body" },
        { "{", "body" },
        { """{ "maxAttempts": "3" }""", "maxAttempts" },
        { """{ "maxAttempts": 2.5 }""", "maxAttempts" },
    };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task An_invalid_body_returns_400_detailing_the_field(string body, string field)
    {
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value, body);

        await AssertInvalidAsync(response, field);
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task An_invalid_idempotency_key_returns_400()
    {
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);

        using var response = await RetryAsync(original.Id.Value, key: "clé");

        await AssertInvalidAsync(response, "Idempotency-Key");
    }

    [Fact]
    public async Task A_body_that_is_not_json_returns_415()
    {
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);
        using var client = factory.CreateClient();
        using var content = new StringContent("maxAttempts=3", Encoding.UTF8, "text/plain");

        using var response = await client.PostAsync(new Uri($"/api/v1/jobs/{original.Id}/retry", UriKind.Relative), content, _cancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, await CountRetriesAsync(original.Id));
    }

    [Fact]
    public async Task A_retry_is_logged_with_the_failed_job_and_the_new_one()
    {
        var logs = new CapturedLogs();
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            // The test hosts log from Warning only.
            builder.UseSetting($"Logging:LogLevel:{typeof(JobEndpoints).FullName}", "Information");
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs));
        });
        var original = Failed(CsvTransform);
        await _data.SaveAsync(original);
        using var client = host.CreateClient();

        using var response = await client.PostAsync(new Uri($"/api/v1/jobs/{original.Id}/retry", UriKind.Relative), content: null, _cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
        var log = Assert.Single(logs.Entries, entry => entry.Category == typeof(JobEndpoints).FullName && entry.Values.ContainsKey("OriginalJobId"));
        Assert.Equal(LogLevel.Information, log.Level);
        Assert.Equal(original.Id.Value, log.Values["OriginalJobId"]);
        Assert.Equal(id, log.Values["JobId"]);
    }

    /// <summary>A job of the type that failed on its first attempt (fatal error <c>input_read_failed</c>).</summary>
    private static Job Failed(
        string type = CsvTransform,
        int maxAttempts = 3,
        TimeSpan? timeout = default,
        IReadOnlyDictionary<string, string>? labels = null,
        JsonElement? payload = null)
    {
        var createdAt = Now().AddMinutes(-1);
        var job = Job.Submit(
            JobType.Parse(type),
            payload ?? Json("""{ "input": "artifact://in" }"""),
            maxAttempts,
            timeout,
            labels,
            ClientIds.Anonymous,
            idempotencyKey: null,
            createdAt);
        Apply(job.Lease(WorkerId, createdAt.AddSeconds(1), LeaseDuration));
        Apply(job.Fail(job.CurrentLease!.Id, Forge.Domain.Jobs.FailureKind.Fatal, new ExecutionError("input_read_failed", "No such artifact."), createdAt.AddSeconds(2), _retry, 0.5));
        Assert.Equal(JobStatus.Failed, job.Status);
        return job;
    }

    private static string NewKey() => $"retry-{Guid.NewGuid()}";

    private async Task<HttpResponseMessage> RetryAsync(Guid id, string? body = null, string? key = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/jobs/{id}/retry", UriKind.Relative));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        if (key is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        }

        return await client.SendAsync(request, _cancellationToken);
    }

    private async Task<HttpResponseMessage> SubmitAsync(string body, string key)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/jobs", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        return await client.SendAsync(request, _cancellationToken);
    }

    private async Task<JsonElement> GetJobAsync(Guid id)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonElement> ListAsync(string query)
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri($"/api/v1/jobs?{query}", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonElement> AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        var problem = await ReadJsonAsync(response);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, problem.GetRawText());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), errors.GetRawText());
        Assert.Contains(messages.EnumerateArray(), message => !string.IsNullOrWhiteSpace(message.GetString()));
        return problem;
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        Json(await response.Content.ReadAsStringAsync(_cancellationToken));

    private async Task<Job> LoadAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        var jobId = new JobId(id);
        return await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == jobId, _cancellationToken);
    }

    private async Task<int> CountRetriesAsync(JobId original)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        return await db.Jobs.CountAsync(job => job.RetryOf == original, _cancellationToken);
    }

    private async Task<long> RowVersionAsync(JobId id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Database
            .SqlQuery<long>($"""SELECT row_version AS "Value" FROM jobs WHERE id = {id.Value}""")
            .SingleAsync(_cancellationToken);
    }
}
