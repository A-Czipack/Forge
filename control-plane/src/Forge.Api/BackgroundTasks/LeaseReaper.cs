using Forge.Application.Jobs;
using Forge.Domain.Jobs;

namespace Forge.Api.BackgroundTasks;

/// <summary>
/// Expires the leases of the workers gone silent (F016): every <see cref="LeaseReaperSettings.Interval"/>, a pass of
/// <see cref="ReapExpiredLeases"/> ends their attempts (<c>LeaseExpired</c>, or <c>Timeout</c> for those that reached their
/// deadline: F020) and queues their jobs again, or ends them. Each expiry is logged as a warning.
/// </summary>
public sealed partial class LeaseReaper(IServiceScopeFactory scopes, LeaseReaperSettings settings, ILogger<LeaseReaper> logger)
    : PeriodicBackgroundTask(scopes, settings.Interval, logger)
{
    protected override string Name => nameof(LeaseReaper);

    protected override async Task RunPassAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await foreach (var lease in services.GetRequiredService<ReapExpiredLeases>().ExecuteAsync(cancellationToken))
        {
            if (lease.Outcome == AttemptOutcome.Timeout)
            {
                LogAttemptTimedOut(lease.JobId, lease.LeaseId, lease.WorkerId, lease.Attempt, lease.Status);
            }
            else
            {
                LogLeaseExpired(lease.JobId, lease.LeaseId, lease.WorkerId, lease.Attempt, lease.Status);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The lease {LeaseId} of job {JobId} expired: worker {WorkerId} reported nothing for attempt {Attempt}. The job is now {Status}.")]
    private partial void LogLeaseExpired(JobId jobId, LeaseId leaseId, string workerId, int attempt, JobStatus status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Attempt {Attempt} of job {JobId} reached its deadline under lease {LeaseId} of worker {WorkerId}: it timed out. The job is now {Status}.")]
    private partial void LogAttemptTimedOut(JobId jobId, LeaseId leaseId, string workerId, int attempt, JobStatus status);
}
