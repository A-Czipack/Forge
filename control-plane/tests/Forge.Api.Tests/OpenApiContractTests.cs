using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forge.Api.Tests;

/// <summary>
/// The OpenAPI document served by Forge.Api is the published contract <c>contracts/openapi/forge-api.v1.json</c>
/// (ADR-0008). After a deliberate change of the API, regenerate the file: run the tests with <c>FORGE_UPDATE_OPENAPI=1</c>.
/// </summary>
public sealed class OpenApiContractTests(ForgeApiFactory factory)
    : IClassFixture<ForgeApiFactory>
{
    private const string UpdateVariable = "FORGE_UPDATE_OPENAPI";

    private static readonly JsonSerializerOptions _format = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Fact]
    public async Task The_served_openapi_document_is_the_published_contract()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();
        var served = Format(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), cancellationToken));
        var path = ContractPath();

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            await File.WriteAllTextAsync(path, served, cancellationToken);
        }

        Assert.True(File.Exists(path), $"{path} is missing: run the tests with {UpdateVariable}=1 to generate it.");
        var published = (await File.ReadAllTextAsync(path, cancellationToken)).ReplaceLineEndings("\n");
        Assert.True(
            published == served,
            $"The API differs from {path}. If the change is deliberate (and backward compatible within v1), "
            + $"run the tests with {UpdateVariable}=1 and commit the file.");
    }

    /// <summary>Indented with LF line endings and a final newline, as the repository files.</summary>
    private static string Format(string json) => JsonNode.Parse(json)!.ToJsonString(_format) + "\n";

    private static string ContractPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var contracts = Path.Combine(directory.FullName, "contracts");
            if (Directory.Exists(Path.Combine(contracts, "proto")))
            {
                return Path.Combine(contracts, "openapi", "forge-api.v1.json");
            }
        }

        throw new InvalidOperationException($"contracts/ not found above {AppContext.BaseDirectory}.");
    }
}
