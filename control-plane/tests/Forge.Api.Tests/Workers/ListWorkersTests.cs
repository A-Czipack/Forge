using System.Net;
using System.Text.Json;
using Forge.Api.Tests.Jobs;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;

namespace Forge.Api.Tests.Workers;

/// <summary><c>GET /api/v1/workers</c> (F009), against PostgreSQL, with workers registered through gRPC.</summary>
public sealed class ListWorkersTests(ForgeApiDatabaseFactory factory) : IDisposable
{
    private static readonly string[] _itemFields =
        ["id", "jobTypes", "labels", "lastHeartbeatAt", "maxConcurrency", "registeredAt", "status", "version"];

    private readonly WorkerTestClient _client = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Registered_workers_are_listed_by_id_with_their_capabilities_and_status_offline_ones_included()
    {
        // Same prefix, so that the two workers follow each other in the list.
        var prefix = NewWorkerId();
        var online = $"{prefix}-b";
        var offline = $"{prefix}-a";
        var before = JobTestData.Now();
        await _client.RegisterWorkerAsync(Request(online, ["csv.transform", "sql.query"], maxConcurrency: 4, version: "1.2.0", ("zone", "eu-west")));
        await _client.RegisterWorkerAsync(Request(offline, ["csv.transform"], maxConcurrency: 1, version: ""));
        await _client.DeregisterWorkerAsync(offline);
        var after = JobTestData.Now();

        var items = await ListAsync();

        var ids = items.Select(item => item.GetProperty("id").GetString()).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
        var mine = items.Where(item => item.GetProperty("id").GetString()!.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        Assert.Equal([offline, online], mine.Select(item => item.GetProperty("id").GetString()));
        Assert.All(mine, item => Assert.Equal(_itemFields, item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));

        var first = mine[0];
        Assert.Equal(["csv.transform"], first.GetProperty("jobTypes").EnumerateArray().Select(type => type.GetString()));
        Assert.Equal(1, first.GetProperty("maxConcurrency").GetInt32());
        Assert.Equal(string.Empty, first.GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("labels").ValueKind);
        Assert.Equal("Offline", first.GetProperty("status").GetString());

        var second = mine[1];
        Assert.Equal(["csv.transform", "sql.query"], second.GetProperty("jobTypes").EnumerateArray().Select(type => type.GetString()));
        Assert.Equal(4, second.GetProperty("maxConcurrency").GetInt32());
        Assert.Equal("1.2.0", second.GetProperty("version").GetString());
        Assert.Equal("eu-west", second.GetProperty("labels").GetProperty("zone").GetString());
        Assert.Equal("Online", second.GetProperty("status").GetString());
        var registeredAt = second.GetProperty("registeredAt").GetDateTimeOffset();
        Assert.InRange(registeredAt, before, after);
        Assert.Equal(TimeSpan.Zero, registeredAt.Offset);
        Assert.Equal(registeredAt, second.GetProperty("lastHeartbeatAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_reregistered_worker_is_listed_once_with_its_latest_capabilities()
    {
        var id = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"]));
        await _client.RegisterWorkerAsync(Request(id, ["sql.query"]));

        var item = Assert.Single(await ListAsync(), item => item.GetProperty("id").GetString() == id);

        Assert.Equal(["sql.query"], item.GetProperty("jobTypes").EnumerateArray().Select(type => type.GetString()));
    }

    private async Task<List<JsonElement>> ListAsync()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/api/v1/workers", UriKind.Relative), _cancellationToken);
        var body = await response.Content.ReadAsStringAsync(_cancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var list = JobTestData.Json(body);
        Assert.Equal(["items"], list.EnumerateObject().Select(property => property.Name));
        return [.. list.GetProperty("items").EnumerateArray()];
    }
}
