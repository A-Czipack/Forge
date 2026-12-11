using System.Text.Json.Nodes;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Forge.Api.Jobs;

/// <summary>
/// OpenAPI description of the query parameters of <c>GET /api/v1/jobs</c>. They are bound as text so that
/// <see cref="ListJobs"/> reports every invalid one in a 400; the contract still gives their real type and bounds.
/// </summary>
internal static class ListJobsOpenApi
{
    public static Task DescribeParameters(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            (parameter.Description, parameter.Schema) = parameter.Name switch
            {
                ListJobs.Fields.Type => (
                    "Only the jobs of this job type, e.g. 'csv.transform'.",
                    new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = JobType.MaxLength }),
                ListJobs.Fields.Status => (
                    "Only the jobs in this status.",
                    new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = [.. Enum.GetNames<JobStatus>().Select(name => (JsonNode)JsonValue.Create(name))],
                    }),
                ListJobs.Fields.Limit => (
                    $"Maximum number of jobs of the page, from 1 to {ListJobs.MaxLimit}. Default: {ListJobs.DefaultLimit}.",
                    new OpenApiSchema
                    {
                        Type = JsonSchemaType.Integer,
                        Format = "int32",
                        Minimum = "1",
                        Maximum = ListJobs.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Default = JsonValue.Create(ListJobs.DefaultLimit),
                    }),
                ListJobs.Fields.Cursor => (
                    "The nextCursor of the previous page, as is; none for the first page.",
                    new OpenApiSchema { Type = JsonSchemaType.String }),
                _ => (parameter.Description, parameter.Schema),
            };
        }

        return Task.CompletedTask;
    }
}
