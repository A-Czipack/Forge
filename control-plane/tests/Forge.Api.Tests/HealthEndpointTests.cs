using System.Net;

namespace Forge.Api.Tests;

public sealed class HealthEndpointTests(ForgeApiFactory factory)
    : IClassFixture<ForgeApiFactory>
{
    [Fact]
    public async Task Get_health_returns_200_healthy()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(cancellationToken));
    }
}
