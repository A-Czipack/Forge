using System.Net;
using System.Text.Json;
using Forge.Api.Tests.Workers;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;

namespace Forge.Api.Tests.JobTypes;

/// <summary><c>GET /api/v1/job-types</c> (F014), against PostgreSQL, with workers registered through gRPC.</summary>
public sealed class ListJobTypesTests(ForgeApiDatabaseFactory factory) : IDisposable
{
    private static readonly string[] _itemFields =
        ["defaultMaxAttempts", "defaultTimeoutSeconds", "maxMaxAttempts", "maxPayloadBytes", "onlineWorkers", "type"];

    private readonly WorkerTestClient _client = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task The_catalogue_is_listed_by_type_with_its_parameters()
    {
        var items = await ListAsync();

        Assert.Equal(
            [.. TestJobTypes.All.Append("csv.transform").Order(StringComparer.Ordinal)],
            items.Select(item => item.GetProperty("type").GetString()));
        Assert.All(items, item => Assert.Equal(_itemFields, item.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));

        var csv = items.Single(item => item.GetProperty("type").GetString() == "csv.transform");
        Assert.Equal(3, csv.GetProperty("defaultMaxAttempts").GetInt32());
        Assert.Equal(10, csv.GetProperty("maxMaxAttempts").GetInt32());
        Assert.Equal(600, csv.GetProperty("defaultTimeoutSeconds").GetInt32());
        Assert.Equal(65_536, csv.GetProperty("maxPayloadBytes").GetInt32());

        var bounded = items.Single(item => item.GetProperty("type").GetString() == TestJobTypes.Bounded);
        Assert.Equal(2, bounded.GetProperty("defaultMaxAttempts").GetInt32());
        Assert.Equal(4, bounded.GetProperty("maxMaxAttempts").GetInt32());
        Assert.Equal(90, bounded.GetProperty("defaultTimeoutSeconds").GetInt32());
        Assert.Equal(100, bounded.GetProperty("maxPayloadBytes").GetInt32());

        var large = items.Single(item => item.GetProperty("type").GetString() == TestJobTypes.Large);
        Assert.Equal(JsonValueKind.Null, large.GetProperty("defaultTimeoutSeconds").ValueKind);
        Assert.Equal(1024 * 1024, large.GetProperty("maxPayloadBytes").GetInt32());
    }

    [Fact]
    public async Task Each_type_counts_its_online_workers_not_the_draining_ones_and_types_missing_from_the_catalogue_are_not_listed()
    {
        // Only this test declares TestJobTypes.Listed.
        var unknown = $"t{Guid.NewGuid():N}.unlisted";
        string first = NewWorkerId(), second = NewWorkerId(), stopped = NewWorkerId(), draining = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(first, [TestJobTypes.Listed, unknown]));
        await _client.RegisterWorkerAsync(Request(second, [TestJobTypes.Listed]));
        await _client.RegisterWorkerAsync(Request(stopped, [TestJobTypes.Listed]));
        await _client.DeregisterWorkerAsync(stopped);
        await _client.RegisterWorkerAsync(Request(draining, [TestJobTypes.Listed]));
        await _client.DrainWorkerAsync(draining);

        var items = await ListAsync();

        var listed = items.Single(item => item.GetProperty("type").GetString() == TestJobTypes.Listed);
        Assert.Equal(2, listed.GetProperty("onlineWorkers").GetInt32());
        Assert.DoesNotContain(items, item => item.GetProperty("type").GetString() == unknown);

        await _client.DeregisterWorkerAsync(first);
        listed = (await ListAsync()).Single(item => item.GetProperty("type").GetString() == TestJobTypes.Listed);
        Assert.Equal(1, listed.GetProperty("onlineWorkers").GetInt32());
    }

    private async Task<IReadOnlyList<JsonElement>> ListAsync()
    {
        using var http = factory.CreateClient();
        using var response = await http.GetAsync(new Uri("/api/v1/job-types", UriKind.Relative), _cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_cancellationToken));
        Assert.Equal(["items"], document.RootElement.EnumerateObject().Select(property => property.Name));
        return [.. document.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone())];
    }
}
