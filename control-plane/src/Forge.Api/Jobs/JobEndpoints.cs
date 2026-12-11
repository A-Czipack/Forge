using System.ComponentModel;
using System.Text.Json;
using Forge.Application;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Forge.Api.Jobs;

/// <summary>Public REST API of the jobs (ADR-0008), under <c>/api/v1/jobs</c>.</summary>
public static partial class JobEndpoints
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    private const string BodyField = "body";

    private const string SubmissionInvalidTitle = "The job submission is invalid.";

    private const string RetryInvalidTitle = "The job retry is invalid.";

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

        jobs.MapPost("/{id:guid}/retry", RetryAsync)
            .WithName("RetryJob")
            .WithSummary("Retry a Failed job.")
            .WithDescription(
                "Submits a new job with the type, payload, labels and timeoutSeconds of the Failed job, and its maxAttempts "
                + "unless the body gives one; its retryOf is the id of the Failed job, which is left unchanged. "
                + "Answers like a submission: 202 with the Location of the new job. The new job is validated against the current "
                + "catalogue: 400 with the extension code 'unknown_job_type' when its type has left it, 400 errors.payload when "
                + "the payload exceeds the current maxPayloadBytes of the type. 409 with the extension currentStatus when the job "
                + "is not Failed. With an Idempotency-Key already used by the client: 200 and the existing job when it is the same "
                + "retry (same Failed job, same effective maxAttempts), 409 with the extension jobId otherwise.")
            .Accepts<RetryJobRequest>("application/json")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                // The body is optional: without it, the new job keeps the maxAttempts of the Failed job.
                if (operation.RequestBody is OpenApiRequestBody body)
                {
                    body.Required = false;
                }

                return Task.CompletedTask;
            });

        jobs.MapPost("/{id:guid}/cancel", CancelAsync)
            .WithName("CancelJob")
            .WithSummary("Cancel a job.")
            .WithDescription(
                "Without body. A Queued job (waiting for a retry included) is Cancelled at once and never leased. A Running job "
                + "stays Running with cancelRequested true until its worker stops it: the job then ends Cancelled, or Succeeded or "
                + "Failed if the worker reports that outcome first. Idempotent: 202 without effect for a job already Cancelled or "
                + "whose cancellation was already requested. 409 with the extension currentStatus for a Succeeded or Failed job.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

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
            return Invalid(FieldOf(exception.Path), "The JSON value is not valid here.", SubmissionInvalidTitle);
        }

        if (body is null)
        {
            return Invalid(BodyField, "The request body is required.", SubmissionInvalidTitle);
        }

        var command = new SubmitJobCommand(
            ClientIds.Anonymous,
            body.Type,
            body.Payload,
            body.MaxAttempts,
            body.TimeoutSeconds,
            body.Labels?.ToDictionary(label => label.Key, label => (string?)label.Value, StringComparer.Ordinal),
            idempotencyKey);

        return Answer(await submitJob.ExecuteAsync(command, cancellationToken), request, "submission", SubmissionInvalidTitle);
    }

    private static async Task<Results<Accepted<SubmitJobResponse>, Ok<SubmitJobResponse>, ValidationProblem, ProblemHttpResult>> RetryAsync(
        [Description("Id of the Failed job to retry.")] Guid id,
        HttpRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)]
        [Description("Makes the retry idempotent for the client: 1 to 255 printable ASCII characters. An empty value counts as absent.")]
        string? idempotencyKey,
        [FromServices] RetryJob retryJob,
        [FromServices] IOptions<JsonOptions> jsonOptions,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        int? maxAttempts = null;
        if (HasBody(request))
        {
            if (!request.HasJsonContentType())
            {
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status415UnsupportedMediaType,
                    detail: "The request body, when given, must be JSON (Content-Type: application/json).");
            }

            RetryJobRequest? body;
            try
            {
                body = await request.ReadFromJsonAsync<RetryJobRequest>(jsonOptions.Value.SerializerOptions, cancellationToken);
            }
            catch (JsonException exception)
            {
                return Invalid(FieldOf(exception.Path), "The JSON value is not valid here.", RetryInvalidTitle);
            }

            if (body is null)
            {
                return Invalid(BodyField, "The request body, when given, must be a JSON object.", RetryInvalidTitle);
            }

            maxAttempts = body.MaxAttempts;
        }

        if (id == Guid.Empty)
        {
            return JobNotFound(id);
        }

        switch (await retryJob.ExecuteAsync(new RetryJobCommand(new JobId(id), maxAttempts, idempotencyKey), cancellationToken))
        {
            case RetriedJobNotFound:
                return JobNotFound(id);

            case RetriedJobNotFailed notFailed:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Only a Failed job can be retried.",
                    detail: $"Job {id} is {notFailed.Job.Status}: only a Failed job can be retried.",
                    extensions: new Dictionary<string, object?> { ["currentStatus"] = notFailed.Job.Status.ToString() });

            case RetrySubmitted retry:
                if (retry.Submission is JobSubmitted submitted)
                {
                    var logger = loggerFactory.CreateLogger(typeof(JobEndpoints).FullName!);
                    LogJobRetried(logger, retry.Original.Id.Value, submitted.Job.Id.Value);
                }

                return Answer(retry.Submission, request, "retry", RetryInvalidTitle);

            default:
                throw new InvalidOperationException("Unexpected retry result.");
        }
    }

    private static async Task<Results<Accepted<CancelJobResponse>, ProblemHttpResult>> CancelAsync(
        [Description("Id of the job to cancel.")] Guid id,
        [FromServices] CancelJob cancelJob,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
        {
            return JobNotFound(id);
        }

        switch (await cancelJob.ExecuteAsync(new JobId(id), cancellationToken))
        {
            case CancelledJobNotFound:
                return JobNotFound(id);

            case CancelledJobFinished finished:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "A finished job cannot be cancelled.",
                    detail: $"Job {id} is {finished.Job.Status}: it cannot be cancelled.",
                    extensions: new Dictionary<string, object?> { ["currentStatus"] = finished.Job.Status.ToString() });

            case CancelAccepted accepted:
                var logger = loggerFactory.CreateLogger(typeof(JobEndpoints).FullName!);
                LogCancellationRequested(logger, id, accepted.Job.Status);
                return TypedResults.Accepted(Location(id), CancelJobResponse.From(accepted.Job));

            default:
                throw new InvalidOperationException("Unexpected cancellation result.");
        }
    }

    private static async Task<Results<Ok<JobResponse>, ProblemHttpResult>> GetAsync(
        [Description("Job id, as returned by the submission.")] Guid id,
        [FromServices] GetJob getJob,
        CancellationToken cancellationToken)
    {
        var job = id == Guid.Empty ? null : await getJob.ExecuteAsync(new JobId(id), cancellationToken);
        return job is null ? JobNotFound(id) : TypedResults.Ok(JobResponse.From(job));
    }

    private static async Task<Results<Ok<JobListResponse>, ValidationProblem>> ListAsync(
        [FromQuery(Name = ListJobs.Fields.Type)] string? type,
        [FromQuery(Name = ListJobs.Fields.Status)] string? status,
        [FromQuery(Name = ListJobs.Fields.Limit)] string? limit,
        [FromQuery(Name = ListJobs.Fields.Cursor)] string? cursor,
        [FromQuery(Name = ListJobs.Fields.ErrorCode)] string? errorCode,
        [FromQuery(Name = ListJobs.Fields.RetryOf)] string? retryOf,
        [FromServices] ListJobs listJobs,
        CancellationToken cancellationToken)
    {
        switch (await listJobs.ExecuteAsync(new ListJobsQuery(type, status, limit, cursor, errorCode, retryOf), cancellationToken))
        {
            case JobPage page:
                return TypedResults.Ok(JobListResponse.From(page));

            case ListJobsInvalid invalid:
                return TypedResults.ValidationProblem(invalid.Errors, title: "The job list query is invalid.");

            default:
                throw new InvalidOperationException("Unexpected list result.");
        }
    }

    /// <summary>The answer to a submission, or to the submission of a retry (<paramref name="what"/>).</summary>
    private static Results<Accepted<SubmitJobResponse>, Ok<SubmitJobResponse>, ValidationProblem, ProblemHttpResult> Answer(
        SubmitJobResult result,
        HttpRequest request,
        string what,
        string invalidTitle)
    {
        switch (result)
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
                    detail: $"The idempotency key was already used by job {conflict.Existing.Id} with a different {what}.",
                    extensions: new Dictionary<string, object?> { ["jobId"] = conflict.Existing.Id.Value });

            case SubmissionInvalid invalid:
                return TypedResults.ValidationProblem(
                    invalid.Errors,
                    title: invalidTitle,
                    extensions: invalid.Code is null ? null : new Dictionary<string, object?> { ["code"] = invalid.Code });

            default:
                throw new InvalidOperationException($"Unexpected {what} result.");
        }
    }

    /// <summary>
    /// False when the request has no body: no Content-Length nor Transfer-Encoding in HTTP/1.1, an empty stream in
    /// HTTP/2, or a Content-Length of 0.
    /// </summary>
    private static bool HasBody(HttpRequest request) =>
        request.ContentLength is not 0
        && request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != false;

    private static ProblemHttpResult JobNotFound(Guid id) =>
        TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No job has the id {id}.");

    private static ValidationProblem Invalid(string field, string message, string title) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] }, title: title);

    /// <summary>Field of a JSON error from its path ("$.maxAttempts" → "maxAttempts"); the whole body for "$".</summary>
    private static string FieldOf(string? path) =>
        path is not null && path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : BodyField;

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed job {OriginalJobId} retried manually as job {JobId}.")]
    private static partial void LogJobRetried(ILogger logger, Guid originalJobId, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cancellation of job {JobId} requested: the job is {Status}.")]
    private static partial void LogCancellationRequested(ILogger logger, Guid jobId, JobStatus status);
}
