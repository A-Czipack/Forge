using System.ComponentModel;
using System.Text.Json;
using Forge.Domain.Jobs;

namespace Forge.Api.Jobs;

/// <summary>A job as returned by <c>GET /api/v1/jobs/{id}</c>. Fields without a value are null.</summary>
public sealed record JobResponse(
    [property: Description("Job id (UUIDv7).")] Guid Id,
    [property: Description("Job type, e.g. 'csv.transform'.")] string Type,
    [property: Description("Current status of the job.")] JobStatus Status,
    [property: Description("Input parameters of the job, as submitted.")] JsonElement Payload,
    [property: Description("Key/value pairs classifying the job, as submitted; null when it has none.")] IReadOnlyDictionary<string, string>? Labels,
    [property: Description("Maximum number of attempts.")] int MaxAttempts,
    [property: Description("Maximum duration of an attempt, in seconds; null when neither the submission nor its job type gave one.")] int? TimeoutSeconds,
    [property: Description("Number of attempts started so far.")] int AttemptCount,
    [property: Description("True when a cancellation was requested while the job was running.")] bool CancelRequested,
    [property: Description("Id of the Failed job this job is a manual retry of (POST /api/v1/jobs/{id}/retry); null for a job submitted normally.")] Guid? RetryOf,
    [property: Description("Submission time, UTC.")] DateTimeOffset CreatedAt,
    [property: Description("Time from which a Queued job may be given to a worker, UTC: its submission, or its next attempt after a retry delay; null in the other statuses.")] DateTimeOffset? AvailableAt,
    [property: Description("Start of the first attempt, UTC; null until then.")] DateTimeOffset? StartedAt,
    [property: Description("Time the job reached a terminal status (Succeeded, Failed, Cancelled), UTC; null until then.")] DateTimeOffset? FinishedAt,
    [property: Description("Latest progress reported by the worker of the current attempt, or of the last one once it ended; null until that worker reports one. Updated with its heartbeats.")] JobProgressResponse? Progress,
    [property: Description("Output of the job; set only when it has Succeeded.")] JsonElement? Result,
    [property: Description("Error that made the job fail; set only when it has Failed.")] JobErrorResponse? Error,
    [property: Description("Attempts of the job, in order.")] IReadOnlyList<JobAttemptResponse> Attempts)
{
    public static JobResponse From(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(
            job.Id.Value,
            job.Type.Value,
            job.Status,
            job.Payload,
            job.Labels,
            job.MaxAttempts,
            job.Timeout is { } timeout ? (int)timeout.TotalSeconds : null,
            job.AttemptCount,
            job.CancelRequested,
            job.RetryOf?.Value,
            job.CreatedAt,
            job.Status == JobStatus.Queued ? job.AvailableAt : null,
            job.StartedAt,
            job.FinishedAt,
            JobProgressResponse.From(job.Progress),
            job.Status == JobStatus.Succeeded ? job.Result : null,
            job.Status == JobStatus.Failed ? JobErrorResponse.From(job.LastError) : null,
            [.. job.Attempts.Select(JobAttemptResponse.From)]);
    }
}

/// <summary>Progress of the current or last attempt of a job, as its worker reported it.</summary>
public sealed record JobProgressResponse(
    [property: Description("Fraction done, from 0.0 to 1.0; null when the worker reported only a message.")] float? Value,
    [property: Description("Free message of the worker, e.g. '50000 rows read', at most 512 characters; null when none.")] string? Message,
    [property: Description("Time of the heartbeat that brought the latest change, UTC.")] DateTimeOffset UpdatedAt)
{
    public static JobProgressResponse? From(Progress? progress) =>
        progress is null ? null : new(progress.Value, progress.Message, progress.UpdatedAt);
}

/// <summary>One execution of a job by a worker.</summary>
public sealed record JobAttemptResponse(
    [property: Description("Rank of the attempt, starting at 1.")] int Number,
    [property: Description("Worker that ran the attempt.")] string WorkerId,
    [property: Description("Outcome of the attempt; Running while it is in progress.")] AttemptOutcome Outcome,
    [property: Description("Start of the attempt, UTC.")] DateTimeOffset StartedAt,
    [property: Description("End of the attempt, UTC; null while it is running.")] DateTimeOffset? FinishedAt,
    [property: Description("Error of the attempt, when it failed.")] JobErrorResponse? Error)
{
    public static JobAttemptResponse From(Attempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return new(attempt.Number, attempt.WorkerId, attempt.Outcome, attempt.StartedAt, attempt.FinishedAt, JobErrorResponse.From(attempt.Error));
    }
}

/// <summary>Error of a job or of an attempt.</summary>
public sealed record JobErrorResponse(
    [property: Description("Stable machine-readable code, e.g. 'LeaseExpired'.")] string Code,
    [property: Description("Human-readable message.")] string Message)
{
    public static JobErrorResponse? From(ExecutionError? error) =>
        error is null ? null : new(error.Code, error.Message);
}
