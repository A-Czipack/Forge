using Forge.Application.Workers;

namespace Forge.Api.BackgroundTasks;

/// <summary>
/// Marks offline the workers gone silent (F016): every <see cref="DefaultPeriod"/>, a pass of <see cref="MarkSilentWorkersOffline"/>.
/// Informational: the leases decide who executes a job.
/// </summary>
public sealed partial class WorkerLivenessTracker(IServiceScopeFactory scopes, ILogger<WorkerLivenessTracker> logger)
    : PeriodicBackgroundTask(scopes, DefaultPeriod, logger)
{
    /// <summary>Time between two passes: 15 seconds.</summary>
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(15);

    protected override string Name => nameof(WorkerLivenessTracker);

    protected override async Task RunPassAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        foreach (var worker in await services.GetRequiredService<MarkSilentWorkersOffline>().ExecuteAsync(cancellationToken))
        {
            LogWorkerOffline(worker.Id, worker.LastHeartbeatAt);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker {WorkerId} is offline: no sign of life since {LastHeartbeatAt:O}.")]
    private partial void LogWorkerOffline(string workerId, DateTimeOffset lastHeartbeatAt);
}
