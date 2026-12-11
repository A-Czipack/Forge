using System.Text.Json;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>
/// <see cref="JobNotificationListener"/>: one listening connection waking the watches of the notified job types.
/// Each test uses a listener of its own and job types of its own (<c>listen.*</c>).
/// </summary>
public sealed class JobNotificationListenerTests(PostgresDatabase database)
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _silence = TimeSpan.FromMilliseconds(500);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_watch_is_woken_by_the_jobs_of_its_types_only()
    {
        await using var listener = NewListener();
        var watched = NewJobType();
        using var watch = await listener.WatchAsync([watched, NewJobType()], _cancellationToken);

        await QueueAsync(NewJobType());
        Assert.False(await watch.WaitAsync(_silence, _cancellationToken));

        await QueueAsync(watched);
        Assert.True(await watch.WaitAsync(_wait, _cancellationToken));

        // The signal resets once consumed.
        Assert.False(await watch.WaitAsync(_silence, _cancellationToken));
    }

    [Fact]
    public async Task A_notification_received_while_nobody_waits_is_kept_for_the_next_wait()
    {
        await using var listener = NewListener();
        var type = NewJobType();
        using var watch = await listener.WatchAsync([type], _cancellationToken);

        await QueueAsync(type);
        await Task.Delay(_silence, _cancellationToken);

        Assert.True(await watch.WaitAsync(TimeSpan.FromMilliseconds(1), _cancellationToken));
    }

    [Fact]
    public async Task Every_watch_of_a_type_is_woken_and_a_disposed_watch_is_forgotten()
    {
        await using var listener = NewListener();
        var type = NewJobType();
        using var first = await listener.WatchAsync([type], _cancellationToken);
        var second = await listener.WatchAsync([type], _cancellationToken);
        Assert.Equal(2, listener.WatchCount);

        await QueueAsync(type);
        Assert.True(await first.WaitAsync(_wait, _cancellationToken));
        Assert.True(await second.WaitAsync(_wait, _cancellationToken));

        second.Dispose();
        Assert.Equal(1, listener.WatchCount);
    }

    [Fact]
    public async Task Cancelling_a_wait_ends_it_at_once()
    {
        await using var listener = NewListener();
        using var watch = await listener.WatchAsync([NewJobType()], _cancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(TimeSpan.FromSeconds(30), cancellation.Token));
    }

    [Fact]
    public async Task After_losing_its_connection_the_listener_reconnects_and_wakes_every_watch()
    {
        await using var listener = NewListener();
        var type = NewJobType();
        using var watch = await listener.WatchAsync([type], _cancellationToken);

        await TerminateListeningSessionsAsync();

        // Reconnected (first retry after a second): woken, since notifications may have been missed meanwhile.
        Assert.True(await watch.WaitAsync(_wait, _cancellationToken));
        Assert.False(await watch.WaitAsync(_silence, _cancellationToken));

        await QueueAsync(type);
        Assert.True(await watch.WaitAsync(_wait, _cancellationToken));
    }

    [Fact]
    public async Task Without_a_database_the_watch_still_starts_and_times_out()
    {
        // Nothing listens on this port: the first connection attempt fails, the waits rely on their timeout.
        await using var listener = new JobNotificationListener(
            "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2",
            NullLogger<JobNotificationListener>.Instance);
        using var watch = await listener.WatchAsync([NewJobType()], _cancellationToken);

        Assert.False(await watch.WaitAsync(TimeSpan.FromMilliseconds(100), _cancellationToken));
    }

    private static JobType NewJobType() => JobType.Parse($"listen.t{Guid.NewGuid():N}");

    private JobNotificationListener NewListener() =>
        new(database.ConnectionString, NullLogger<JobNotificationListener>.Instance);

    /// <summary>Ends, on the server, the sessions of the listeners (only this test class starts listeners).</summary>
    private async Task TerminateListeningSessionsAsync()
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(_cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE application_name = @name",
            connection);
        command.Parameters.AddWithValue("name", JobNotificationListener.ApplicationName);
        Assert.Equal(1L, await command.ExecuteScalarAsync(_cancellationToken));
    }

    private async Task QueueAsync(JobType type)
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        using var payload = JsonDocument.Parse("{}");
        db.Jobs.Add(Job.Submit(type, payload.RootElement, 1, null, null, "client-1", null, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(_cancellationToken);
    }
}
