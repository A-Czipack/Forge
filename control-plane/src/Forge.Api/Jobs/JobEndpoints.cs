using System.ComponentModel;
using System.Text.Json;
using Forge.Application;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;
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
                + "The job type must be in the catalogue (GET /api/v1/job-types), which gives the defaults of maxAttempts and "
                + "timeoutSeconds and the bounds of maxAttempts and of the payload size; otherwise 400 with the extension "
                + "code 'unknown_job_type'. "
                + "With an Idempotency-Key already used by the client: 200 and the existing job when the submission is the same "
                + "(same type, payload as JSON, maxAttempts, timeoutSeconds and labels, defaults applied), 409 otherwise.")
            .Accepts<SubmitJobRequest>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        jobs.MapGet("/{id:guid}", GetAsync)
            .WithName("GetJob")
            .WithSummary("Get a job.")
            .WithDescription(
                "State of the job: its submission, its attempts, its result once Succeeded or its error once Failed. "
                + "Fields without a value are null.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        jobs.MapGet("/", ListAsync)
            .WithName("ListJobs")
            .WithSummary("List jobs.")
            .WithDescription(
                "Jobs by submission time, most recent first, without their payload, one page at a time: "
                + "pass the nextCursor of a page as 'cursor', with the same filters, to get the next one. "
                + "A job is listed once whatever is submitted meanwhile; jobs submitted after the first page do not show up in the next ones.")
            .AddOpenApiOperationTransformer(ListJobsOpenApi.DescribeParameters);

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
                return TypedResults.ValidationProblem(
                    invalid.Errors,
                    title: "The job submission is invalid.",
                    extensions: invalid.Code is null ? null : new Dictionary<string, object?> { ["code"] = invalid.Code });

            default:
                throw new InvalidOperationException("Unexpected submission result.");
        }
    }

    private static async Task<Results<Ok<JobResponse>, ProblemHttpResult>> GetAsync(
        [Description("Job id, as returned by the submission.")] Guid id,
        [FromServices] GetJob getJob,
        CancellationToken cancellationToken)
    {
        var job = id == Guid.Empty ? null : await getJob.ExecuteAsync(new JobId(id), cancellationToken);
        return job is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No job has the id {id}.")
            : TypedResults.Ok(JobResponse.From(job));
    }

    private static async Task<Results<Ok<JobListResponse>, ValidationProblem>> ListAsync(
        [FromQuery(Name = ListJobs.Fields.Type)] string? type,
        [FromQuery(Name = ListJobs.Fields.Status)] string? status,
        [FromQuery(Name = ListJobs.Fields.Limit)] string? limit,
        [FromQuery(Name = ListJobs.Fields.Cursor)] string? cursor,
        [FromServices] ListJobs listJobs,
        CancellationToken cancellationToken)
    {
        switch (await listJobs.ExecuteAsync(new ListJobsQuery(type, status, limit, cursor), cancellationToken))
        {
            case JobPage page:
                return TypedResults.Ok(JobListResponse.From(page));

            case ListJobsInvalid invalid:
                return TypedResults.ValidationProblem(invalid.Errors, title: "The job list query is invalid.");

            default:
                throw new InvalidOperationException("Unexpected list result.");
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
