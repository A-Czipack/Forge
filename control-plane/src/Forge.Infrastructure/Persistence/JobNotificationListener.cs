using System.Collections.Concurrent;
using Forge.Application.Jobs;
using Forge.Domain.Jobs;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Forge.Infrastructure.Persistence;

/// <summary>
/// Listens to <c>forge_jobs</c> (<see cref="ForgeDbContext.JobsChannel"/>) for the whole Control Plane instance, on one
/// dedicated connection outside the pool, and wakes in memory the watches of the notified job type (F010). A pooled
/// connection cannot be used: once returned it would keep its <c>LISTEN</c> and buffer the notifications for its next user.
/// Started by the first watch; when the connection drops, it reconnects with a growing delay and then wakes every
/// watch, since notifications may have been lost meanwhile. One instance per host (singleton).
/// </summary>
public sealed partial class JobNotificationListener : IAsyncDisposable
{
    /// <summary><c>application_name</c> of the listening connection, to recognise it among the server's sessions.</summary>
    public const string ApplicationName = "forge-job-listener";

    private static readonly TimeSpan _firstRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly string _connectionString;
    private readonly ILogger<JobNotificationListener> _logger;
    private readonly ConcurrentDictionary<Watch, byte> _watches = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _firstConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _startLock = new();
    private Task? _listening;

    public JobNotificationListener(string connectionString, ILogger<JobNotificationListener> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(logger);
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            ApplicationName = ApplicationName,

            // The connection only waits: probe it, so that a silently broken one is noticed and replaced.
            KeepAlive = 15,
        }.ConnectionString;
        _logger = logger;
    }

    /// <summary>Number of watches in progress, that is of lease requests waiting for jobs on this instance.</summary>
    public int WatchCount => _watches.Count;

    /// <summary>
    /// Starts watching the jobs queued with one of <paramref name="jobTypes"/>. The first watch of the instance
    /// starts listening and waits for the first connection attempt, so that it misses no notification once listening.
    /// </summary>
    public async Task<IJobQueueWatch> WatchAsync(IReadOnlyCollection<JobType> jobTypes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobTypes);
        ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);

        var watch = new Watch(this, jobTypes.Select(type => type.Value));
        _watches.TryAdd(watch, 0);
        try
        {
            EnsureListening();
            await _firstConnection.Task.WaitAsync(cancellationToken);
            return watch;
        }
        catch
        {
            watch.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        await _stopping.CancelAsync();
        Task? listening;
        lock (_startLock)
        {
            listening = _listening;
        }

        if (listening is not null)
        {
            await listening;
        }

        _stopping.Dispose();
    }

    private void EnsureListening()
    {
        lock (_startLock)
        {
            _listening ??= Task.Run(() => ListenAsync(_stopping.Token));
        }
    }

    private async Task ListenAsync(CancellationToken stopping)
    {
        var retryDelay = _firstRetryDelay;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                connection.Notification += OnNotification;
                await connection.OpenAsync(stopping);
                await using (var command = new NpgsqlCommand($"LISTEN {ForgeDbContext.JobsChannel}", connection))
                {
                    await command.ExecuteNonQueryAsync(stopping);
                }

                LogListening(ForgeDbContext.JobsChannel);
                retryDelay = _firstRetryDelay;

                // After a failed attempt or a lost connection, jobs may have been queued while nothing listened: let
                // every waiting request look again. Before the first attempt, the watches wait for it before looking.
                if (!_firstConnection.TrySetResult())
                {
                    WakeAll();
                }
                while (true)
                {
                    await connection.WaitAsync(stopping);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Any failure of the connection is retried; the waiting requests rescan meanwhile.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogListeningFailed(exception, ForgeDbContext.JobsChannel, retryDelay);
                _firstConnection.TrySetResult();
            }

            try
            {
                await Task.Delay(retryDelay, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            retryDelay = retryDelay * 2 < _maxRetryDelay ? retryDelay * 2 : _maxRetryDelay;
        }
    }

    private void OnNotification(object sender, NpgsqlNotificationEventArgs notification)
    {
        if (notification.Channel != ForgeDbContext.JobsChannel)
        {
            return;
        }

        foreach (var watch in _watches.Keys)
        {
            if (watch.Watches(notification.Payload))
            {
                watch.Signal();
            }
        }
    }

    private void WakeAll()
    {
        foreach (var watch in _watches.Keys)
        {
            watch.Signal();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening to the job notifications of channel {Channel}.")]
    private partial void LogListening(string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Listening to the job notifications of channel {Channel} failed; retrying in {RetryDelay}. Waiting lease requests look for jobs every second meanwhile.")]
    private partial void LogListeningFailed(Exception exception, string channel, TimeSpan retryDelay);

    /// <summary>
    /// A watch: an auto-reset signal, set by the notifications of its job types. A signal set while nobody waits
    /// is kept for the next wait.
    /// </summary>
    private sealed class Watch(JobNotificationListener listener, IEnumerable<string> jobTypes) : IJobQueueWatch
    {
        private readonly HashSet<string> _jobTypes = new(jobTypes, StringComparer.Ordinal);
        private TaskCompletionSource _signal = NewSignal();

        public bool Watches(string jobType) => _jobTypes.Contains(jobType);

        public void Signal() => Volatile.Read(ref _signal).TrySetResult();

        public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var signal = Volatile.Read(ref _signal);
            try
            {
                await signal.Task.WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return false;
            }

            // Reset before the caller looks for jobs: a notification arriving from now on is kept for the next wait.
            Interlocked.CompareExchange(ref _signal, NewSignal(), signal);
            return true;
        }

        public void Dispose() => listener._watches.TryRemove(this, out _);

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
