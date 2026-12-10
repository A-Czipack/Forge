using Forge.Domain;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Jobs;

/// <summary>What <see cref="CompleteJob"/> and <see cref="FailJob"/> share: finding the job of a lease, and saving a transition.</summary>
internal static class JobLeases
{
    /// <summary>The job one of whose attempts has this lease, current or not (to recognise a replay); null when none has.</summary>
    public static Task<Job?> FindAsync(IForgeDbContext db, LeaseId leaseId, CancellationToken cancellationToken) =>
        db.Jobs.SingleOrDefaultAsync(job => job.Attempts.Any(attempt => attempt.LeaseId == leaseId), cancellationToken);

    public static JobLeaseRejected Unknown(string leaseId) => new(leaseId, $"No attempt has the lease {leaseId}.");

    /// <summary>Saves an applied transition; a replay is recorded without saving, a rejection is fencing.</summary>
    public static async Task<ReportJobOutcomeResult> SaveAsync(
        IForgeDbContext db,
        Job job,
        string leaseId,
        TransitionResult transition,
        CancellationToken cancellationToken)
    {
        if (transition.Error is { } error)
        {
            return new JobLeaseRejected(leaseId, error.Message);
        }

        if (!transition.IsReplay)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return new JobOutcomeRecorded(job, transition.IsReplay);
    }
}
