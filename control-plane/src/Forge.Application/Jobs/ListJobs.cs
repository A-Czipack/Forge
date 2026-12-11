using System.Globalization;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>A request for a page of jobs, as received from a client, not validated yet: <see cref="ListJobs"/> checks it.</summary>
/// <param name="Type">Only the jobs of this job type.</param>
/// <param name="Status">Only the jobs in this status, by its name (<c>Queued</c>, <c>Running</c>…).</param>
/// <param name="Limit">Maximum number of jobs of the page, as text: an integer from 1 to <see cref="ListJobs.MaxLimit"/>.</param>
/// <param name="Cursor">The <see cref="JobPage.NextCursor"/> of the previous page; none for the first page.</param>
/// <param name="ErrorCode">Only the jobs whose last error has this code (F018), e.g. <c>LeaseExpired</c>.</param>
/// <param name="RetryOf">Only the manual retries of this job (F018), by its id.</param>
/// <remarks>Null or empty means the parameter was not given.</remarks>
public sealed record ListJobsQuery(string? Type, string? Status, string? Limit, string? Cursor, string? ErrorCode = null, string? RetryOf = null);

/// <summary>Outcome of <see cref="ListJobs"/>.</summary>
public abstract record ListJobsResult;

/// <summary>
/// A page of jobs, most recent first. <paramref name="NextCursor"/> resumes after its last job;
/// null when no job follows.
/// </summary>
public sealed record JobPage(IReadOnlyList<JobSummary> Jobs, JobCursor? NextCursor) : ListJobsResult;

/// <summary>The query is invalid: messages by parameter name (as in the public API).</summary>
public sealed record ListJobsInvalid(IReadOnlyDictionary<string, string[]> Errors) : ListJobsResult;

/// <summary>
/// Use case: lists the jobs by creation time, most recent first, one page at a time (F007).
/// Pages follow each other by keyset (creation time, then id, both descending): a job is listed once
/// whatever is submitted meanwhile, and jobs submitted after the first page do not show up in the next ones.
/// </summary>
public sealed class ListJobs(IForgeDbContext db)
{
    public const int DefaultLimit = 20;

    public const int MaxLimit = 100;

    /// <summary>Longest error code of the <see cref="Fields.ErrorCode"/> filter.</summary>
    public const int MaxErrorCodeLength = 128;

    /// <summary>Parameter names of the errors, as in the public API.</summary>
    public static class Fields
    {
        public const string Type = "type";
        public const string Status = "status";
        public const string Limit = "limit";
        public const string Cursor = "cursor";
        public const string ErrorCode = "errorCode";
        public const string RetryOf = "retryOf";
    }

    public async Task<ListJobsResult> ExecuteAsync(ListJobsQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var errors = new ValidationErrors();
        var filter = Validate(query, errors);
        if (filter is null)
        {
            return new ListJobsInvalid(errors.ToDictionary());
        }

        var jobs = db.Jobs.AsNoTracking();
        if (filter.Type is { } type)
        {
            jobs = jobs.Where(job => job.Type == type);
        }

        if (filter.Status is { } status)
        {
            jobs = jobs.Where(job => job.Status == status);
        }

        if (filter.ErrorCode is { } errorCode)
        {
            jobs = jobs.Where(job => job.LastError!.Code == errorCode);
        }

        if (filter.RetryOf is { } retryOf)
        {
            jobs = jobs.Where(job => job.RetryOf == retryOf);
        }

        if (filter.After is { } after)
        {
            // (created_at, id) < (after.CreatedAt, after.Id), written so that the created_at indexes bound the scan.
            var createdAt = after.CreatedAt;
            var id = after.Id;
            jobs = jobs.Where(job => job.CreatedAt <= createdAt && (job.CreatedAt < createdAt || job.Id < id));
        }

        // One more job than the page tells whether another page follows.
        var page = await jobs
            .OrderByDescending(job => job.CreatedAt)
            .ThenByDescending(job => job.Id)
            .Take(filter.Limit + 1)
            .Select(job => new JobSummary(
                job.Id,
                job.Type,
                job.Status,
                job.AttemptCount,
                job.MaxAttempts,
                job.Labels,
                job.LastError!.Code,
                job.CreatedAt,
                job.StartedAt,
                job.FinishedAt))
            .ToListAsync(cancellationToken);

        if (page.Count <= filter.Limit)
        {
            return new JobPage(page, NextCursor: null);
        }

        page.RemoveAt(filter.Limit);
        return new JobPage(page, JobCursor.After(page[^1]));
    }

    private static Filter? Validate(ListJobsQuery query, ValidationErrors errors)
    {
        JobType? type = null;
        if (!string.IsNullOrEmpty(query.Type) && !JobType.TryParse(query.Type, out type))
        {
            errors.Add(Fields.Type, $"The job type must be formatted 'domain.action[.vN]' in lower case, in at most {JobType.MaxLength} characters.");
        }

        JobStatus? status = null;
        if (!string.IsNullOrEmpty(query.Status))
        {
            status = Enum.GetValues<JobStatus>().Select(value => (JobStatus?)value).FirstOrDefault(value => value.ToString() == query.Status);
            if (status is null)
            {
                errors.Add(Fields.Status, $"The status must be one of {string.Join(", ", Enum.GetNames<JobStatus>())}.");
            }
        }

        var limit = DefaultLimit;
        if (!string.IsNullOrEmpty(query.Limit)
            && (!int.TryParse(query.Limit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit))
        {
            errors.Add(Fields.Limit, $"The limit must be an integer from 1 to {MaxLimit}.");
        }

        JobCursor? after = null;
        if (!string.IsNullOrEmpty(query.Cursor) && !JobCursor.TryParse(query.Cursor, out after))
        {
            errors.Add(Fields.Cursor, "The cursor is not valid: pass the nextCursor of a previous page as is.");
        }

        string? errorCode = null;
        if (!string.IsNullOrEmpty(query.ErrorCode))
        {
            errorCode = query.ErrorCode;
            if (errorCode.Length > MaxErrorCodeLength)
            {
                errors.Add(Fields.ErrorCode, $"The error code must have 1 to {MaxErrorCodeLength} characters.");
            }
        }

        JobId? retryOf = null;
        if (!string.IsNullOrEmpty(query.RetryOf))
        {
            if (Guid.TryParse(query.RetryOf, out var id) && id != Guid.Empty)
            {
                retryOf = new JobId(id);
            }
            else
            {
                errors.Add(Fields.RetryOf, "The retried job must be given by its id, a UUID.");
            }
        }

        return errors.Count == 0 ? new Filter(type, status, limit, after, errorCode, retryOf) : null;
    }

    private sealed record Filter(JobType? Type, JobStatus? Status, int Limit, JobCursor? After, string? ErrorCode, JobId? RetryOf);
}
