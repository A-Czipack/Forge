using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Forge.Api.OpenApi;

/// <summary>OpenAPI document of the public REST API, served at <c>/openapi/v1.json</c> and exported to contracts/openapi (ADR-0008).</summary>
public static class OpenApiExtensions
{
    public const string DocumentName = "v1";

    public static IServiceCollection AddForgeOpenApi(this IServiceCollection services) =>
        services.AddOpenApi(DocumentName, options =>
        {
            // Free JSON values of the API (payload, result) are JSON objects.
            options.CreateSchemaReferenceId = type =>
                IsJsonValue(type.Type) ? "JsonObject" : OpenApiOptions.CreateDefaultSchemaReferenceId(type);
            options.AddSchemaTransformer((schema, context, _) =>
            {
                if (IsJsonValue(context.JsonTypeInfo.Type))
                {
                    schema.Type = JsonSchemaType.Object;
                    schema.Description ??= "A JSON object.";
                }

                return Task.CompletedTask;
            });

            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Forge API";
                document.Info.Version = "v1";
                document.Info.Description = "Public API of Forge, the distributed job execution engine: submit jobs, follow them, exchange their files as artifacts, and see the registered workers.";

                // The servers depend on the request (host, port): the exported contract must not.
                document.Servers?.Clear();
                return Task.CompletedTask;
            });
        });

    private static bool IsJsonValue(Type type) => type == typeof(JsonElement) || type == typeof(JsonElement?);
}
