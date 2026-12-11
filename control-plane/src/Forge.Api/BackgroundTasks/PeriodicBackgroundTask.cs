namespace Forge.Api.BackgroundTasks;

/// <summary>
/// Background task of the Control Plane that runs a pass every <see cref="Period"/>, the first one a period after the start,
/// each in its own DI scope (docs/architecture/control-plane.md §6). A failed pass (database unavailable…) is logged and
/// the next one takes place as usual: the task never stops the host.
/// </summary>
public abstract partial class PeriodicBackgroundTask(IServiceScopeFactory scopes, TimeSpan period, ILogger logger) : BackgroundService
{
    /// <summary>Time between two passes.</summary>
    public TimeSpan Period { get; } = period > TimeSpan.Zero
        ? period
        : throw new ArgumentOutOfRangeException(nameof(period), period, "The period must be positive.");

    /// <summary>Name of the task in the logs.</summary>
    protected abstract string Name { get; }

    /// <summary>One pass, with the services of its scope.</summary>
    protected abstract Task RunPassAsync(IServiceProvider services, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Period);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunPassSafelyAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }

    private async Task RunPassSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await RunPassAsync(scope.ServiceProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any failure of a pass is logged: the next pass must take place, and the host must not stop.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPassFailed(logger, exception, Name, Period);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A pass of {Task} failed; the next one takes place in {Period}.")]
    private static partial void LogPassFailed(ILogger logger, Exception exception, string task, TimeSpan period);
}
