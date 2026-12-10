using System.Text.Json;
using Forge.Domain.Jobs;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Forge.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>NOTIFY forge_jobs</c> emitted by <see cref="ForgeDbContext"/> when jobs are inserted. Other test
/// classes insert jobs concurrently: only the job types of this class (<c>notify.*</c>) are observed.
/// </summary>
public sealed class JobNotificationTests(PostgresDatabase database)
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _silence = TimeSpan.FromMilliseconds(500);
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Inserting_jobs_notifies_each_of_their_job_types_once_committed()
    {
        await using var listener = await ListenAsync();
        var types = new[] { "notify.first", "notify.second", "notify.first" };

        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            db.Jobs.AddRange(types.Select(NewJob));
            await db.SaveChangesAsync(_cancellationToken);
        }

        Assert.Equal(["notify.first", "notify.second"], await listener.ReceiveAsync(2, _wait, _cancellationToken));
    }

    [Fact]
    public async Task No_notification_is_delivered_while_the_insert_is_not_committed()
    {
        await using var listener = await ListenAsync();
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(_cancellationToken);
        db.Jobs.Add(NewJob("notify.rolled_back"));
        await db.SaveChangesAsync(_cancellationToken);

        Assert.Empty(await listener.ReceiveAsync(1, _silence, _cancellationToken));
        await transaction.RollbackAsync(_cancellationToken);
        Assert.Empty(await listener.ReceiveAsync(1, _silence, _cancellationToken));
    }

    [Fact]
    public async Task Updating_a_job_emits_no_notification()
    {
        var job = NewJob("notify.updated");
        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            db.Jobs.Add(job);
            await db.SaveChangesAsync(_cancellationToken);
        }

        await using var listener = await ListenAsync();
        await using (var scope = database.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            var loaded = await db.Jobs.SingleAsync(j => j.Id == job.Id, _cancellationToken);
            Assert.True(loaded.RequestCancel(_now).IsSuccess);
            await db.SaveChangesAsync(_cancellationToken);
        }

        Assert.Empty(await listener.ReceiveAsync(1, _silence, _cancellationToken));
    }

    private static Job NewJob(string type)
    {
        using var payload = JsonDocument.Parse("{}");
        return Job.Submit(JobType.Parse(type), payload.RootElement, 1, null, null, "client-1", null, _now);
    }

    private async Task<Listener> ListenAsync()
    {
        // Outside the pool: a pooled connection keeps its LISTEN once returned, and buffers the notifications
        // received meanwhile, which a later test would then get from it as if they were its own.
        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(_cancellationToken);
        var listener = new Listener(connection);
        await using var command = new NpgsqlCommand($"LISTEN {ForgeDbContext.JobsChannel}", connection);
        await command.ExecuteNonQueryAsync(_cancellationToken);
        return listener;
    }

    /// <summary>A dedicated connection listening to the jobs channel.</summary>
    private sealed class Listener : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly List<string> _payloads = [];

        public Listener(NpgsqlConnection connection)
        {
            _connection = connection;
            _connection.Notification += (_, notification) =>
            {
                if (notification.Channel == ForgeDbContext.JobsChannel && notification.Payload.StartsWith("notify.", StringComparison.Ordinal))
                {
                    _payloads.Add(notification.Payload);
                }
            };
        }

        /// <summary>Waits until <paramref name="count"/> notifications arrived or <paramref name="timeout"/> elapsed; returns those received.</summary>
        public async Task<IReadOnlyList<string>> ReceiveAsync(int count, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (_payloads.Count < count && DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                await _connection.WaitAsync(remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1), cancellationToken);
            }

            var received = _payloads.ToList();
            _payloads.Clear();
            return received;
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
