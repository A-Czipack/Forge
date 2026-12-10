using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Forge.Api.Tests.Artifacts;

/// <summary><c>GET /api/v1/artifacts/{id}</c> (F008), against PostgreSQL and a temporary artifact directory.</summary>
[Collection(ArtifactTestGroup.Name)]
public sealed class DownloadArtifactTests(ForgeApiDatabaseFactory factory)
{
    private static readonly Uri _artifacts = new("/api/v1/artifacts", UriKind.Relative);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_download_gives_back_the_content_with_its_media_type_length_and_etag()
    {
        var content = RandomNumberGenerator.GetBytes(250_000);
        using var client = factory.CreateClient();
        var (location, sha256) = await UploadAsync(client, content, "text/csv; charset=utf-8", fileName: null);

        using var response = await client.GetAsync(location, _cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync(_cancellationToken));
        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(content.Length, response.Content.Headers.ContentLength);
        Assert.Equal($"\"{sha256}\"", response.Headers.ETag?.Tag);
        Assert.False(response.Headers.ETag!.IsWeak);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), sha256);
        Assert.Null(response.Content.Headers.ContentDisposition);
    }

    [Fact]
    public async Task An_artifact_uploaded_with_a_file_name_is_downloaded_as_an_attachment_of_that_name()
    {
        using var client = factory.CreateClient();
        var (location, _) = await UploadAsync(client, [1, 2, 3], "text/csv", "orders 2026-12.csv");

        using var response = await client.GetAsync(location, _cancellationToken);

        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal("orders 2026-12.csv", disposition.FileNameStar);
        Assert.Equal("orders 2026-12.csv", disposition.FileName);
    }

    [Fact]
    public async Task An_artifact_uploaded_without_media_type_is_downloaded_as_application_octet_stream()
    {
        using var client = factory.CreateClient();
        var (location, _) = await UploadAsync(client, [1, 2, 3], contentType: null, fileName: null);

        using var response = await client.GetAsync(location, _cancellationToken);

        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_download_with_the_etag_as_if_none_match_is_304()
    {
        using var client = factory.CreateClient();
        var (location, sha256) = await UploadAsync(client, [1, 2, 3], "text/csv", fileName: null);
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{sha256}\""));

        using var response = await client.SendAsync(request, _cancellationToken);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(_cancellationToken));
    }

    [Theory]
    [InlineData("0195c3a0-0000-7000-8000-000000000000")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public async Task An_unknown_artifact_is_404(string id)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri($"/api/v1/artifacts/{id}", UriKind.Relative), _cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private async Task<(Uri Location, string Sha256)> UploadAsync(HttpClient client, byte[] content, string? contentType, string? fileName)
    {
        var body = new ByteArrayContent(content);
        body.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);
        if (fileName is not null)
        {
            body.Headers.Add("X-Forge-Filename", fileName);
        }

        using var response = await client.PostAsync(_artifacts, body, _cancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_cancellationToken)).RootElement;
        return (response.Headers.Location!, json.GetProperty("sha256").GetString()!);
    }
}
