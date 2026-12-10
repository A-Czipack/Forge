using System.Net;
using System.Text.Json;
using static Forge.Api.Tests.Jobs.JobTestData;

namespace Forge.Api.Tests.Jobs;

/// <summary><c>GET /api/v1/jobs</c> (F007), against PostgreSQL. Each test lists the jobs of its own job type.</summary>
public sealed class ListJobsTests(ForgeApiDatabaseFactory factory)
{
    private static readonly string[] _itemFields =
        ["attemptCount", "createdAt", "finishedAt", "id", "labels", "maxAttempts", "startedAt", "status", "type"];

    private readonly JobTestData _data = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paging_250_jobs_by_100_returns_each_job_exactly_once_even_while_jobs_are_submitted()
    {
        var type = NewJobType();
        var start = Now().AddHours(-1);

        // Five jobs per creation time: the order must not rely on created_at alone.
        var jobs = Enumerable.Range(0, 250).Select(i => NewJob(type, start.AddMilliseconds(i / 5))).ToList();
        await _data.SaveAsync(jobs);

        var seen = new List<JsonElement>();
        var pages = new List<int>();
        string? cursor = null;
        do
        {
            var page = await ListOkAsync($"type={type}&limit=100" + (cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}"));
            var items = page.GetProperty("items").EnumerateArray().ToList();
            pages.Add(items.Count);
            seen.AddRange(items);
            cursor = page.GetProperty("nextCursor").GetString();

            // Jobs submitted during the walk: more recent than every listed job.
            await _data.SaveAsync(NewJob(type), NewJob(type));
        }
        while (cursor is not null);

        Assert.Equal([100, 100, 50], pages);
        var expected = jobs
            .OrderByDescending(job => job.CreatedAt)
            .ThenByDescending(job => job.Id)
            .Select(job => job.Id.Value);
        Assert.Equal(expected, seen.Select(item => item.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Jobs_are_listed_most_recent_first_by_pages_of_20_by_default()
    {
        var type = NewJobType();
        var start = Now().AddMinutes(-1);
        var jobs = Enumerable.Range(0, 21).Select(i => NewJob(type, start.AddSeconds(i))).ToList();
        await _data.SaveAsync(jobs);

        var first = await ListOkAsync($"type={type}");
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await ListOkAsync($"type={type}&cursor={Uri.EscapeDataString(cursor!)}");

        Assert.Equal(
            jobs.AsEnumerable().Reverse().Take(20).Select(job => job.Id.Value),
            first.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(jobs[0].Id.Value, Assert.Single(second.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task A_page_that_holds_the_last_jobs_has_no_next_cursor()
    {
        var type = NewJobType();
        await _data.SaveAsync(NewJob(type), NewJob(type));

        var page = await ListOkAsync($"type={type}&limit=2");

        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task An_item_is_a_summary_of_the_job_without_its_payload()
    {
        var type = NewJobType();
        var job = NewJob(type, labels: new Dictionary<string, string> { ["tenant"] = "billing" });
        var startedAt = job.CreatedAt.AddSeconds(1);
        var finishedAt = startedAt.AddSeconds(1);
        Apply(job.Lease(WorkerId, startedAt, LeaseDuration));
        Apply(job.Complete(job.CurrentLease!.Id, Json("""{ "rows": 3 }"""), finishedAt));
        var queued = NewJob(type, job.CreatedAt.AddSeconds(-1));
        await _data.SaveAsync(job, queued);

        var items = (await ListOkAsync($"type={type}")).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.Equal(_itemFields, item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));
        var item = items[0];
        Assert.Equal(job.Id.Value, item.GetProperty("id").GetGuid());
        Assert.Equal(type, item.GetProperty("type").GetString());
        Assert.Equal("Succeeded", item.GetProperty("status").GetString());
        Assert.Equal(1, item.GetProperty("attemptCount").GetInt32());
        Assert.Equal(3, item.GetProperty("maxAttempts").GetInt32());
        Assert.Equal("billing", item.GetProperty("labels").GetProperty("tenant").GetString());
        Assert.Equal(job.CreatedAt, item.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(startedAt, item.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(finishedAt, item.GetProperty("finishedAt").GetDateTimeOffset());
        Assert.Equal(queued.Id.Value, items[1].GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("labels").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("startedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("finishedAt").ValueKind);
    }

    [Fact]
    public async Task The_type_and_status_filters_combine()
    {
        var type = NewJobType();
        var other = NewJobType();
        var queued = NewJob(type);
        var running = NewJob(type);
        Apply(running.Lease(WorkerId, running.CreatedAt.AddSeconds(1), LeaseDuration));
        var cancelled = NewJob(type);
        Apply(cancelled.RequestCancel(cancelled.CreatedAt.AddSeconds(1)));
        var otherRunning = NewJob(other);
        Apply(otherRunning.Lease(WorkerId, otherRunning.CreatedAt.AddSeconds(1), LeaseDuration));
        await _data.SaveAsync(queued, running, cancelled, otherRunning);

        Assert.Equal([running.Id.Value], await ListIdsAsync($"type={type}&status=Running"));
        Assert.Equal([queued.Id.Value], await ListIdsAsync($"status=Queued&type={type}"));
        Assert.Equal([cancelled.Id.Value], await ListIdsAsync($"type={type}&status=Cancelled"));
        Assert.Empty(await ListIdsAsync($"type={type}&status=Failed"));
        Assert.Equal([otherRunning.Id.Value], await ListIdsAsync($"type={other}&status=Running"));
        Assert.Equal(
            new[] { queued, running, cancelled }.Select(job => job.Id.Value).Order(),
            (await ListIdsAsync($"type={type}")).Order());

        var page = await ListOkAsync("status=Running&limit=100");
        Assert.All(page.GetProperty("items").EnumerateArray(), item => Assert.Equal("Running", item.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Empty_parameters_count_as_absent()
    {
        var page = await ListOkAsync("type=&status=&limit=&cursor=");

        Assert.InRange(page.GetProperty("items").GetArrayLength(), 0, 20);
    }

    [Theory]
    [InlineData("limit=0", "limit")]
    [InlineData("limit=101", "limit")]
    [InlineData("limit=-1", "limit")]
    [InlineData("limit=1.5", "limit")]
    [InlineData("limit=%2B5", "limit")]
    [InlineData("limit=abc", "limit")]
    [InlineData("limit=99999999999", "limit")]
    [InlineData("status=queued", "status")]
    [InlineData("status=1", "status")]
    [InlineData("status=Done", "status")]
    [InlineData("type=CSV.transform", "type")]
    [InlineData("type=csv", "type")]
    [InlineData("cursor=not-a-cursor", "cursor")]
    [InlineData("cursor=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "cursor")]
    [InlineData("cursor=AAAA", "cursor")]
    public async Task An_invalid_parameter_is_400_naming_it(string query, string field)
    {
        using var response = await ListAsync(query);

        var errors = await AssertValidationProblemAsync(response);
        Assert.Equal([field], errors.EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public async Task Every_invalid_parameter_is_reported_at_once()
    {
        using var response = await ListAsync("type=Bad&status=Done&limit=0&cursor=x");

        var errors = await AssertValidationProblemAsync(response);
        Assert.Equal(["cursor", "limit", "status", "type"], errors.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    private async Task<HttpResponseMessage> ListAsync(string query)
    {
        using var client = factory.CreateClient();
        return await client.GetAsync(new Uri($"/api/v1/jobs?{query}", UriKind.Relative), _cancellationToken);
    }

    private async Task<JsonElement> ListOkAsync(string query)
    {
        using var response = await ListAsync(query);
        var body = await response.Content.ReadAsStringAsync(_cancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        var page = Json(body);
        Assert.Equal(["items", "nextCursor"], page.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        return page;
    }

    private async Task<List<Guid>> ListIdsAsync(string query) =>
        [.. (await ListOkAsync(query)).GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid())];

    private async Task<JsonElement> AssertValidationProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = Json(await response.Content.ReadAsStringAsync(_cancellationToken));
        var errors = problem.GetProperty("errors");
        Assert.All(errors.EnumerateObject(), error => Assert.Contains(error.Value.EnumerateArray(), message => !string.IsNullOrWhiteSpace(message.GetString())));
        return errors;
    }
}
