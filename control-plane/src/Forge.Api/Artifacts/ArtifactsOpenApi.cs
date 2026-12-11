using Forge.Domain.Artifacts;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Forge.Api.Artifacts;

/// <summary>OpenAPI description of the raw contents of the artifact endpoints: any media type, as binary.</summary>
internal static class ArtifactsOpenApi
{
    private const string AnyMediaType = "*/*";

    public static Task DescribeUpload(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Description = "Raw content of the artifact. Its Content-Type is stored and given back by the download.",
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal) { [AnyMediaType] = Binary() },
        };
        return Task.CompletedTask;
    }

    public static Task DescribeDownload(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        operation.Responses ??= [];
        operation.Responses["200"] = new OpenApiResponse
        {
            Description = "Content of the artifact, in the media type it was uploaded with.",
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal) { [AnyMediaType] = Binary() },
            Headers = new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal)
            {
                ["ETag"] = Header($"SHA-256 of the content, quoted: {Artifact.Sha256Length} lowercase hexadecimal digits."),
                ["Content-Length"] = Header("Size of the content, in bytes.", JsonSchemaType.Integer),
                ["Content-Disposition"] = Header("attachment with the file name of the upload; absent when it had none."),
            },
        };
        operation.Responses["304"] = new OpenApiResponse { Description = "If-None-Match matches the ETag: the content is unchanged (artifacts are immutable)." };
        return Task.CompletedTask;
    }

    private static OpenApiMediaType Binary() =>
        new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } };

    private static OpenApiHeader Header(string description, JsonSchemaType type = JsonSchemaType.String) =>
        new() { Description = description, Schema = new OpenApiSchema { Type = type } };
}
