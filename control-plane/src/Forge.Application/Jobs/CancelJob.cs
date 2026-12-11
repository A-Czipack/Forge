using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>Outcome of <see cref="CancelJob"/>.</summary>
public abstract record CancelJobResult;

/// <summary>
/// The cancellation is taken into account: <paramref name="Job"/> is Cancelled (it was queued, or already Cancelled), or
/// Running with <see cref="Job.CancelRequested"/> set, its worker being told by its next heartbeat.
/// </summary>
public sealed record CancelAccepted(Job Job) : CancelJobResult;

/// <summary>No job has this id.</summary>
public sealed record CancelledJobNotFound : CancelJobResult;

/// <summary>The job is Succeeded or Failed: it cannot be cancelled. <paramref name="Job"/> is as found, unchanged.</summary>
public sealed record CancelledJobFinished(Job Job) : CancelJobResult;

/// <summary>
/// Use case: a client cancels a job (F019, <see cref="Job.RequestCancel"/>). A queued job is Cancelled at once and never
/// leased; a running job is flagged and its worker stops it. Idempotent: a repeated request, on a running job already
/// flagged or on a job already Cancelled, changes nothing. A concurrent change of the job (leased or ended meanwhile) is
/// read again and the request applied to its new state.
/// </summary>
public sealed class CancelJob(IForgeDbContext db, IClock clock)
{
    public async Task<CancelJobResult> ExecuteAsync(JobId jobId, CancellationToken cancellationToken = default) =>
        await OptimisticConcurrency.RetryAsync(db, token => CancelAsync(jobId, token), cancellationToken);

    private async Task<CancelJobResult> CancelAsync(JobId jobId, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return new CancelledJobNotFound();
        }

        var transition = job.RequestCancel(clock.UtcNow);
        if (!transition.IsSuccess)
        {
            return new CancelledJobFinished(job);
        }

        if (!transition.IsReplay)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new CancelAccepted(job);
    }
}
