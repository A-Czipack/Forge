using System.ComponentModel;
using System.Text.Json;
using Forge.Application;
using Forge.Application.Jobs;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Forge.Api.Jobs;

/// <summary>Public REST API of the jobs (ADR-0008), under <c>/api/v1/jobs</c>.</summary>
public static class JobEndpoints
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    private const string BodyField = "body";

    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var jobs = endpoints.MapGroup("/api/v1/jobs").WithTags("Jobs");

        jobs.MapPost("/", SubmitAsync)
            .WithName("SubmitJob")
            .WithSummary("Submit a job.")
            .WithDescription(
                "Persists the job, queued, before answering 202 with its Location. "
                + "With an Idempotency-Key already used by the client: 200 and the existing job when the submission is the same "
                + "(same type, payload as JSON, maxAttempts, timeoutSeconds and labels, defaults applied), 409 otherwise.")
            .Accepts<SubmitJobRequest>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        return endpoints;
    }

    public static string Location(Guid jobId) => $"/api/v1/jobs/{jobId}";

    private static async Task<Results<Accepted<SubmitJobResponse>, Ok<SubmitJobResponse>, ValidationProblem, ProblemHttpResult>> SubmitAsync(
        HttpRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)]
        [Description("Makes the submission idempotent for the client: 1 to 255 printable ASCII characters. An empty value counts as absent.")]
        string? idempotencyKey,
        [FromServices] SubmitJob submitJob,
        [FromServices] IOptions<JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status415UnsupportedMediaType,
                detail: "The request body must be JSON (Content-Type: application/json).");
        }

        SubmitJobRequest? body;
        try
        {
            body = await request.ReadFromJsonAsync<SubmitJobRequest>(jsonOptions.Value.SerializerOptions, cancellationToken);
        }
        catch (JsonException exception)
        {
            return Invalid(FieldOf(exception.Path), "The JSON value is not valid here.");
        }

        if (body is null)
        {
            return Invalid(BodyField, "The request body is required.");
        }

        var command = new SubmitJobCommand(
            ClientIds.Anonymous,
            body.Type,
            body.Payload,
            body.MaxAttempts,
            body.TimeoutSeconds,
            body.Labels?.ToDictionary(label => label.Key, label => (string?)label.Value, StringComparer.Ordinal),
            idempotencyKey);

        switch (await submitJob.ExecuteAsync(command, cancellationToken))
        {
            case JobSubmitted submitted:
                var response = SubmitJobResponse.From(submitted.Job);
                return TypedResults.Accepted(Location(response.Id), response);

            case JobAlreadySubmitted existing:
                var replay = SubmitJobResponse.From(existing.Job);
                request.HttpContext.Response.Headers.Location = Location(replay.Id);
                return TypedResults.Ok(replay);

            case IdempotencyKeyConflict conflict:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Idempotency key already used.",
                    detail: $"The idempotency key was already used by job {conflict.Existing.Id} with a different submission.",
                    extensions: new Dictionary<string, object?> { ["jobId"] = conflict.Existing.Id.Value });

            case SubmissionInvalid invalid:
                return TypedResults.ValidationProblem(invalid.Errors, title: "The job submission is invalid.");

            default:
                throw new InvalidOperationException("Unexpected submission result.");
        }
    }

    private static ValidationProblem Invalid(string field, string message) =>
        TypedResults.ValidationProblem(
            new Dictionary<string, string[]> { [field] = [message] },
            title: "The job submission is invalid.");

    /// <summary>Field of a JSON error from its path ("$.maxAttempts" → "maxAttempts"); the whole body for "$".</summary>
    private static string FieldOf(string? path) =>
        path is not null && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : BodyField;
}
