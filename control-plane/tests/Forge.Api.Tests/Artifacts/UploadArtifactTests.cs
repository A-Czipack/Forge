using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Forge.Api.Tests.Artifacts;

/// <summary><c>POST /api/v1/artifacts</c> (F008), against PostgreSQL and a temporary artifact directory.</summary>
[Collection(ArtifactTestGroup.Name)]
public sealed class UploadArtifactTests(ForgeApiDatabaseFactory factory)
{
    private static readonly Uri _artifacts = new("/api/v1/artifacts", UriKind.Relative);
    private static readonly string[] _fields = ["contentType", "id", "sha256", "sizeBytes", "uri"];

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_upload_answers_201_with_the_location_and_the_metadata_of_the_artifact()
    {
        var content = RandomNumberGenerator.GetBytes(300_000);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(_artifacts, Body(content, "text/csv; charset=utf-8"), _cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadJsonAsync(response);
        Assert.Equal(_fields, body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(7, id.Version);
        Assert.Equal($"/api/v1/artifacts/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal($"artifact://{id}", body.GetProperty("uri").GetString());
        Assert.Equal(content.Length, body.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), body.GetProperty("sha256").GetString());
        Assert.Equal("text/csv; charset=utf-8", body.GetProperty("contentType").GetString());
    }

    [Fact]
    public async Task Without_content_type_an_artifact_is_application_octet_stream()
    {
        using var client = factory.CreateClient();
        var request = new ByteArrayContent([1, 2, 3]);
        request.Headers.ContentType = null;

        using var response = await client.PostAsync(_artifacts, request, _cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/octet-stream", (await ReadJsonAsync(response)).GetProperty("contentType").GetString());
    }

    [Fact]
    public async Task An_empty_content_is_an_artifact()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(_artifacts, Body([], "text/csv"), _cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadJsonAsync(response);
        Assert.Equal(0, body.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([])), body.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task The_same_content_uploaded_twice_makes_two_artifacts()
    {
        using var client = factory.CreateClient();

        using var first = await client.PostAsync(_artifacts, Body([1, 2, 3], "text/csv"), _cancellationToken);
        using var second = await client.PostAsync(_artifacts, Body([1, 2, 3], "text/csv"), _cancellationToken);

        var firstBody = await ReadJsonAsync(first);
        var secondBody = await ReadJsonAsync(second);
        Assert.NotEqual(firstBody.GetProperty("id").GetGuid(), secondBody.GetProperty("id").GetGuid());
        Assert.Equal(firstBody.GetProperty("sha256").GetString(), secondBody.GetProperty("sha256").GetString());
    }

    [Theory]
    [InlineData("text", null)]
    [InlineData("not a media type", null)]
    [InlineData(null, "../orders.csv")]
    [InlineData(null, "exports/orders.csv")]
    [InlineData(null, "exports\\orders.csv")]
    [InlineData(null, "..")]
    [InlineData(null, "   ")]
    [InlineData(null, "orders\t.csv")]
    public async Task An_invalid_header_is_400_and_stores_nothing(string? contentType, string? fileName)
    {
        var before = await StoredArtifacts.ReadAsync(factory, _cancellationToken);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, _artifacts) { Content = new ByteArrayContent([1, 2, 3]) };
        if (contentType is not null)
        {
            Assert.True(request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType));
        }

        if (fileName is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation("X-Forge-Filename", fileName));
        }

        using var response = await client.SendAsync(request, _cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var errors = (await ReadJsonAsync(response)).GetProperty("errors");
        Assert.Equal(contentType is null ? "X-Forge-Filename" : "Content-Type", Assert.Single(errors.EnumerateObject()).Name);
        (await StoredArtifacts.ReadAsync(factory, _cancellationToken)).AssertSameAs(before);
    }

    [Fact]
    public async Task A_file_name_of_256_characters_is_400()
    {
        using var client = factory.CreateClient();
        var content = Body([1], "text/csv");
        content.Headers.Add("X-Forge-Filename", new string('a', 256));

        using var response = await client.PostAsync(_artifacts, content, _cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task An_upload_up_to_the_maximum_size_is_stored()
    {
        await using var small = WithMaxSize(1_024);
        using var client = small.CreateClient();

        using var response = await client.PostAsync(_artifacts, Body(new byte[1_024], "text/csv"), _cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task An_upload_announcing_more_than_the_maximum_size_is_413_and_stores_nothing()
    {
        var before = await StoredArtifacts.ReadAsync(factory, _cancellationToken);
        await using var small = WithMaxSize(1_024);
        using var client = small.CreateClient();

        using var response = await client.PostAsync(_artifacts, Body(new byte[1_025], "text/csv"), _cancellationToken);

        await AssertTooLargeAsync(response);
        (await StoredArtifacts.ReadSettledAsync(factory, _cancellationToken)).AssertSameAs(before);
    }

    [Fact]
    public async Task A_streamed_upload_exceeding_the_maximum_size_is_413_and_stores_nothing()
    {
        var before = await StoredArtifacts.ReadAsync(factory, _cancellationToken);
        await using var small = WithMaxSize(100_000);
        using var client = small.CreateClient();
        await using var source = new GeneratedContent(length: 300_000);
        var content = new StreamContent(source);
        Assert.Null(content.Headers.ContentLength);

        using var response = await client.PostAsync(_artifacts, content, _cancellationToken);

        await AssertTooLargeAsync(response, maxSizeBytes: 100_000);
        (await StoredArtifacts.ReadSettledAsync(factory, _cancellationToken)).AssertSameAs(before);
    }

    /// <summary>The same Control Plane (database, artifact directory) with another maximum artifact size.</summary>
    private WebApplicationFactory<Program> WithMaxSize(long maxSizeBytes) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Artifacts:MaxSizeBytes", maxSizeBytes.ToString(CultureInfo.InvariantCulture)));

    private async Task AssertTooLargeAsync(HttpResponseMessage response, long maxSizeBytes = 1_024)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(maxSizeBytes, (await ReadJsonAsync(response)).GetProperty("maxSizeBytes").GetInt64());
    }

    private static ByteArrayContent Body(byte[] content, string contentType)
    {
        var body = new ByteArrayContent(content);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return body;
    }

    private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(_cancellationToken)).RootElement;
}
