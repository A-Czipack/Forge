using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Forge.Application;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Forge.Api.Tests.Jobs;

/// <summary>
/// <c>POST /api/v1/jobs</c> (F006), against PostgreSQL: one test per line of the specification table, and more;
/// defaults and bounds of the job type catalogue (F014), with the types of <see cref="TestJobTypes"/>.
/// </summary>
public sealed class SubmitJobTests(ForgeApiDatabaseFactory factory)
{
    private const string ValidBody = """
        {
          "type": "csv.transform",
          "payload": { "input": "artifact://in", "operations": [ { "op": "select", "columns": ["id"] } ] },
          "maxAttempts": 5,
          "timeoutSeconds": 600,
          "labels": { "tenant": "billing" }
        }
        """;

    private const int MiB = 1024 * 1024;

    /// <summary><c>maxPayloadBytes</c> of <c>csv.transform</c> in appsettings.json.</summary>
    private const int CsvTransformMaxPayloadBytes = 64 * 1024;

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_valid_submission_is_persisted_and_answered_202_with_its_location()
    {
        var before = DateTimeOffset.UtcNow;

        using var response = await PostAsync(ValidBody);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await ReadJsonAsync(response);
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), response.Headers.Location);
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        var createdAt = body.GetProperty("createdAt").GetDateTimeOffset();
        Assert.InRange(createdAt, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(TimeSpan.Zero, createdAt.Offset);
        Assert.Equal(["createdAt", "id", "status"], body.EnumerateObject().Select(property => property.Name).Order());

        var job = await LoadAsync(id);
        Assert.NotNull(job);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Equal("csv.transform", job.Type.Value);
        Assert.True(JsonElement.DeepEquals(Json(ValidBody).GetProperty("payload"), job.Payload), job.Payload.GetRawText());
        Assert.Equal(5, job.MaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(10), job.Timeout);
        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "billing" }, job.Labels);
        Assert.Equal(ClientIds.Anonymous, job.ClientId);
        Assert.Null(job.IdempotencyKey);
        Assert.Equal(createdAt, job.CreatedAt);
    }

    [Theory]
    [InlineData("csv.transform", 3, 600)]
    [InlineData(TestJobTypes.Bounded, 2, 90)]
    [InlineData(TestJobTypes.Large, 3, null)]
    public async Task Omitted_optional_fields_take_the_defaults_of_the_job_type(string type, int maxAttempts, int? timeoutSeconds)
    {
        using var response = await PostAsync($$"""{ "type": "{{type}}", "payload": {} }""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = await LoadAsync((await ReadJsonAsync(response)).GetProperty("id").GetGuid());
        Assert.NotNull(job);
        Assert.Equal(maxAttempts, job.MaxAttempts);
        Assert.Equal(timeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, job.Timeout);
        Assert.Null(job.Labels);
    }

    [Theory]
    [InlineData("csv.transform", 1)]
    [InlineData("csv.transform", 10)]
    [InlineData(TestJobTypes.Bounded, 4)]
    public async Task Max_attempts_up_to_the_maximum_of_the_job_type_are_accepted(string type, int maxAttempts)
    {
        using var response = await PostAsync($$"""{ "type": "{{type}}", "payload": {}, "maxAttempts": {{maxAttempts}} }""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = await LoadAsync((await ReadJsonAsync(response)).GetProperty("id").GetGuid());
        Assert.Equal(maxAttempts, job?.MaxAttempts);
    }

    [Theory]
    [InlineData("csv.transform", CsvTransformMaxPayloadBytes)]
    [InlineData(TestJobTypes.Bounded, 100)]
    [InlineData(TestJobTypes.Large, MiB)]
    public async Task A_payload_of_exactly_the_maximum_size_of_the_job_type_is_accepted(string type, int bytes)
    {
        using var response = await PostAsync(WithPayloadOfBytes(bytes, type));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Theory]
    [InlineData("foo.bar")]
    [InlineData("csv.transform.v2")]
    public async Task A_job_type_missing_from_the_catalogue_returns_400_unknown_job_type(string type)
    {
        var key = NewKey();

        using var response = await PostAsync($$"""{ "type": "{{type}}", "payload": {} }""", key);

        var problem = await AssertInvalidAsync(response, "type");
        Assert.Equal("unknown_job_type", problem.GetProperty("code").GetString());
        Assert.Equal(["type"], problem.GetProperty("errors").EnumerateObject().Select(error => error.Name));
        Assert.Equal(0, await CountByKeyAsync(key));
    }

    [Fact]
    public async Task An_unknown_job_type_is_reported_with_the_errors_that_do_not_depend_on_it()
    {
        // maxAttempts 50 is not checked against a maximum: the type giving it is unknown.
        using var response = await PostAsync(
            """{ "type": "foo.bar", "payload": [], "maxAttempts": 50, "timeoutSeconds": 0, "labels": { " ": "v" } }""",
            key: new string('k', 256));

        var problem = await AssertInvalidAsync(response, "type");
        Assert.Equal("unknown_job_type", problem.GetProperty("code").GetString());
        Assert.Equal(
            ["Idempotency-Key", "labels", "payload", "timeoutSeconds", "type"],
            problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_payload_beyond_the_ceiling_is_refused_whatever_the_job_type()
    {
        using var response = await PostAsync(WithPayloadOfBytes(MiB + 1, "foo.bar"));

        var problem = await AssertInvalidAsync(response, "payload");
        Assert.Equal("unknown_job_type", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_same_idempotency_key_with_the_same_body_returns_200_and_the_existing_job()
    {
        var key = NewKey();
        using var first = await PostAsync(ValidBody, key);
        var id = (await ReadJsonAsync(first)).GetProperty("id").GetGuid();

        using var replay = await PostAsync(ValidBody, key);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var body = await ReadJsonAsync(replay);
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal("Queued", body.GetProperty("status").GetString());
        Assert.Equal(new Uri($"/api/v1/jobs/{id}", UriKind.Relative), replay.Headers.Location);
        Assert.Equal(1, await CountByKeyAsync(key));
    }

    [Fact]
    public async Task The_same_body_is_compared_as_json_with_its_defaults_applied()
    {
        var key = NewKey();
        using var first = await PostAsync("""{ "type": "csv.transform", "payload": { "a": 1, "b": [true, null] } }""", key);

        using var replay = await PostAsync(
            """{"labels":{},"maxAttempts":3,"timeoutSeconds":600,"payload":{"b":[ true,null ],"a":1.0},"type":"csv.transform"}""",
            key);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            (await ReadJsonAsync(first)).GetProperty("id").GetGuid(),
            (await ReadJsonAsync(replay)).GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("""{ "type": "api_tests.other", "payload": { "input": "artifact://in" } }""")]
    [InlineData("""{ "type": "csv.transform", "payload": { "input": "artifact://other" } }""")]
    [InlineData("""{ "type": "csv.transform", "payload": { "input": "artifact://in" }, "maxAttempts": 4 }""")]
    [InlineData("""{ "type": "csv.transform", "payload": { "input": "artifact://in" }, "timeoutSeconds": 60 }""")]
    [InlineData("""{ "type": "csv.transform", "payload": { "input": "artifact://in" }, "labels": { "tenant": "billing" } }""")]
    public async Task The_same_idempotency_key_with_a_different_body_returns_409(string otherBody)
    {
        var key = NewKey();
        using var first = await PostAsync("""{ "type": "csv.transform", "payload": { "input": "artifact://in" } }""", key);
        var id = (await ReadJsonAsync(first)).GetProperty("id").GetGuid();

        using var conflict = await PostAsync(otherBody, key);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("application/problem+json", conflict.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(conflict);
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal(id, problem.GetProperty("jobId").GetGuid());
        Assert.Equal(1, await CountByKeyAsync(key));
    }

    public static TheoryData<string, string> InvalidBodies => new()
    {
        { """{ "payload": {} }""", "type" },
        { """{ "type": "CSV.Transform", "payload": {} }""", "type" },
        { """{ "type": "csv", "payload": {} }""", "type" },
        { $$"""{ "type": "csv.{{new string('x', 61)}}", "payload": {} }""", "type" },
        { """{ "type": 42, "payload": {} }""", "type" },
        { """{ "type": "csv.transform" }""", "payload" },
        { """{ "type": "csv.transform", "payload": null }""", "payload" },
        { """{ "type": "csv.transform", "payload": [1, 2] }""", "payload" },
        { """{ "type": "csv.transform", "payload": "text" }""", "payload" },
        { WithPayloadOfBytes(CsvTransformMaxPayloadBytes + 1), "payload" },
        { WithPayloadOfBytes(101, TestJobTypes.Bounded), "payload" },
        { WithPayloadOfBytes(MiB + 1, TestJobTypes.Large), "payload" },
        { """{ "type": "csv.transform", "payload": {}, "maxAttempts": 0 }""", "maxAttempts" },
        { """{ "type": "csv.transform", "payload": {}, "maxAttempts": 11 }""", "maxAttempts" },
        { """{ "type": "api_tests.bounded", "payload": {}, "maxAttempts": 5 }""", "maxAttempts" },
        { """{ "type": "csv.transform", "payload": {}, "maxAttempts": "many" }""", "maxAttempts" },
        { """{ "type": "csv.transform", "payload": {}, "maxAttempts": 2.5 }""", "maxAttempts" },
        { """{ "type": "csv.transform", "payload": {}, "maxAttempts": "3" }""", "maxAttempts" },
        { """{ "type": "csv.transform", "payload": {}, "timeoutSeconds": 0 }""", "timeoutSeconds" },
        { """{ "type": "csv.transform", "payload": {}, "timeoutSeconds": 86401 }""", "timeoutSeconds" },
        { $$"""{ "type": "csv.transform", "payload": {}, "labels": { {{string.Join(", ", Enumerable.Range(0, 21).Select(i => $"\"k{i}\": \"v\""))}} } }""", "labels" },
        { $$"""{ "type": "csv.transform", "payload": {}, "labels": { "{{new string('k', 64)}}": "v" } }""", "labels" },
        { """{ "type": "csv.transform", "payload": {}, "labels": { " ": "v" } }""", "labels" },
        { $$"""{ "type": "csv.transform", "payload": {}, "labels": { "k": "{{new string('v', 257)}}" } }""", "labels" },
        { """{ "type": "csv.transform", "payload": {}, "labels": { "k": null } }""", "labels" },
        { """{ "type": "csv.transform", "payload": {}, "labels": { "k": 1 } }""", "labels.k" },
        { """{ "type": "csv.transform", "payload": {}, "labels": [] }""", "labels" },
        { """{ "type": "csv.transform", "payload": {""", "payload" },
        { "", "body" },
        { "null", "body" },
        { "[]", "body" },
    };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task An_invalid_body_returns_400_detailing_the_field(string body, string field)
    {
        using var response = await PostAsync(body);

        var problem = await AssertInvalidAsync(response, field);
        Assert.False(problem.TryGetProperty("code", out _), problem.GetRawText());
    }

    public static TheoryData<string> InvalidIdempotencyKeys => new()
    {
        "clé-42",
        "tab\tkey",
        new string('k', 256),
    };

    [Theory]
    [MemberData(nameof(InvalidIdempotencyKeys))]
    public async Task An_invalid_idempotency_key_returns_400(string key)
    {
        using var response = await PostAsync("""{ "type": "csv.transform", "payload": {} }""", key);

        await AssertInvalidAsync(response, "Idempotency-Key");
    }

    [Fact]
    public async Task An_empty_idempotency_key_is_treated_as_absent()
    {
        using var first = await PostAsync("""{ "type": "csv.transform", "payload": {} }""", key: "");
        using var second = await PostAsync("""{ "type": "csv.transform", "payload": {} }""", key: "");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.NotEqual(
            (await ReadJsonAsync(first)).GetProperty("id").GetGuid(),
            (await ReadJsonAsync(second)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task An_idempotency_key_of_255_printable_characters_is_accepted()
    {
        var key = $"{Guid.NewGuid():N} ~!".PadRight(255, 'k');

        using var response = await PostAsync("""{ "type": "csv.transform", "payload": {} }""", key);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Every_invalid_field_is_reported()
    {
        using var response = await PostAsync("""{ "type": "Bad", "payload": [], "maxAttempts": 0, "timeoutSeconds": -1 }""", key: new string('k', 256));

        var problem = await AssertInvalidAsync(response, "type");
        Assert.Equal(
            ["Idempotency-Key", "maxAttempts", "payload", "timeoutSeconds", "type"],
            problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_invalid_submission_creates_no_job()
    {
        var key = NewKey();

        using var response = await PostAsync("""{ "type": "csv.transform", "payload": {}, "maxAttempts": 0 }""", key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await CountByKeyAsync(key));
    }

    [Fact]
    public async Task A_body_that_is_not_json_returns_415()
    {
        using var client = factory.CreateClient();
        using var content = new StringContent("type=csv.transform", Encoding.UTF8, "text/plain");

        using var response = await client.PostAsync(new Uri("/api/v1/jobs", UriKind.Relative), content, _cancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_job_is_committed_before_the_response_and_notified_on_forge_jobs()
    {
        await using var listener = new NpgsqlConnection(factory.ConnectionString);
        await listener.OpenAsync(_cancellationToken);
        var notified = new List<string>();
        listener.Notification += (_, notification) => notified.Add(notification.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {ForgeDbContext.JobsChannel}", listener))
        {
            await listen.ExecuteNonQueryAsync(_cancellationToken);
        }

        using var response = await PostAsync($$"""{ "type": "{{TestJobTypes.Notified}}", "payload": {} }""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await ReadJsonAsync(response)).GetProperty("id").GetGuid();
        await using (var read = new NpgsqlCommand("SELECT status FROM jobs WHERE id = @id", listener))
        {
            read.Parameters.AddWithValue("id", id);
            Assert.Equal("Queued", await read.ExecuteScalarAsync(_cancellationToken));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!notified.Contains(TestJobTypes.Notified) && DateTime.UtcNow < deadline)
        {
            await listener.WaitAsync(TimeSpan.FromMilliseconds(100), _cancellationToken);
        }

        Assert.Contains(TestJobTypes.Notified, notified);
    }

    [Fact]
    public async Task Fifty_concurrent_submissions_with_the_same_key_create_exactly_one_job()
    {
        var key = NewKey();

        var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
        {
            using var response = await PostAsync(ValidBody, key);
            return (response.StatusCode, Id: (await ReadJsonAsync(response)).GetProperty("id").GetGuid());
        }));

        Assert.Equal(1, await CountByKeyAsync(key));
        Assert.Single(responses.Select(response => response.Id).Distinct());
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Accepted);
        Assert.Equal(49, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
    }

    private static string NewKey() => $"order-{Guid.NewGuid()}";

    /// <summary>A submission whose payload is exactly <paramref name="bytes"/> bytes of UTF-8 JSON.</summary>
    private static string WithPayloadOfBytes(int bytes, string type = "csv.transform") =>
        $$"""{ "type": "{{type}}", "payload": {"data":"{{new string('x', bytes - """{"data":""}""".Length)}}"} }""";

    private async Task<HttpResponseMessage> PostAsync(string body, string? key = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/jobs", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        if (key is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", key));
        }

        return await client.SendAsync(request, _cancellationToken);
    }

    private async Task<JsonElement> AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), errors.GetRawText());
        Assert.Contains(messages.EnumerateArray(), message => !string.IsNullOrWhiteSpace(message.GetString()));
        return problem;
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        Json(await response.Content.ReadAsStringAsync(_cancellationToken));

    private async Task<Job?> LoadAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        var jobId = new JobId(id);
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == jobId, _cancellationToken);
    }

    private async Task<int> CountByKeyAsync(string key)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IForgeDbContext>();
        return await db.Jobs.CountAsync(job => job.IdempotencyKey == key, _cancellationToken);
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
