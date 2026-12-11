using Forge.Api.BackgroundTasks;
using Forge.Domain.Jobs;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Forge.Api.Tests.Workers;

/// <summary>The <see cref="LeaseReaper"/> background task (F016), with a short interval, on a database of its own.</summary>
public sealed class LeaseReaperHostTests(ForgeApiDatabaseFactory factory)
{
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Failed_passes_while_PostgreSQL_is_unavailable_are_logged_and_the_next_pass_expires_the_leases()
    {
        var logs = new CapturedLogs();
        await using var harness = await WorkerProtocolHarness.StartIsolatedAsync(factory, builder =>
        {
            builder.UseSetting("LeaseReaper:Interval", "00:00:00.100");
            builder.ConfigureTestServices(services =>
            {
                services.AddHostedService<LeaseReaper>();
                services.AddSingleton<ILoggerProvider>(logs);
            });
        });
        var (workerId, leased) = await harness.LeaseNewJobAsync(maxAttempts: 3);
        var reaper = harness.Services.GetServices<IHostedService>().OfType<LeaseReaper>().Single();
        Assert.Equal(TimeSpan.FromMilliseconds(100), reaper.Period);

        // PostgreSQL unavailable when the lease expires: passes fail, one after the other.
        await harness.Database.MakeUnavailableAsync();
        logs.Clear();
        harness.Clock.Advance(WorkerProtocolHarness.LeaseDuration);
        await WaitUntilAsync(() => FailedPasses(logs).Count() >= 3, "three failed passes");

        // Back: a pass expires the lease.
        await harness.Database.MakeAvailableAsync();
        await WaitUntilAsync(() => Expiries(logs).Any(), "the expiry of the lease");

        var expiry = Assert.Single(Expiries(logs));
        Assert.Equal(LogLevel.Warning, expiry.Level);
        Assert.Equal(leased.JobId, expiry.Values["JobId"]?.ToString());
        Assert.Equal(leased.LeaseId, expiry.Values["LeaseId"]?.ToString());
        Assert.Equal(workerId, expiry.Values["WorkerId"]);
        Assert.Equal(1, expiry.Values["Attempt"]);
        Assert.Equal(JobStatus.Queued, expiry.Values["Status"]);

        // The connections the test opened before the outage were ended with it.
        harness.Database.ClearPool();
        Assert.Equal(JobStatus.Queued, (await harness.LoadJobAsync(leased.JobId)).Status);

        Assert.All(FailedPasses(logs), failure => Assert.NotNull(failure.Exception));
        Assert.False(reaper.ExecuteTask!.IsCompleted);
        Assert.False(harness.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
    }

    private static IEnumerable<CapturedLog> FromReaper(CapturedLogs logs) =>
        logs.Entries.Where(entry => entry.Category == typeof(LeaseReaper).FullName);

    private static IEnumerable<CapturedLog> FailedPasses(CapturedLogs logs) =>
        FromReaper(logs).Where(entry => entry.Level == LogLevel.Error);

    private static IEnumerable<CapturedLog> Expiries(CapturedLogs logs) =>
        FromReaper(logs).Where(entry => entry.Values.ContainsKey("LeaseId"));

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(_patience);
        while (!condition())
        {
            try
            {
                await Task.Delay(50, timeout.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                Assert.Fail($"Still waiting for {what} after {_patience.TotalSeconds} s.");
            }
        }
    }
}
