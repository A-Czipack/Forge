using Forge.Api.Tests.Jobs;
using Forge.Application;
using Forge.Application.Jobs;
using Forge.Application.Workers;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Forge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;
using Job = Forge.Domain.Jobs.Job;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// Forge.Api on the shared database, with a <see cref="ManualClock"/> in place of the system clock, so that the tests
/// of the worker protocol move time forward (lease expiry, retry delay) without waiting. The retry delays have no jitter
/// (<c>Retry:Jitter</c> = 0): 5 s after attempt 1, 10 s after attempt 2… Each test uses its own job types and worker ids.
/// </summary>
internal sealed class WorkerProtocolHarness : IAsyncDisposable
{
    /// <summary>Lease duration of the default configuration.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>Delay before attempt 2, after the failure of attempt 1: the base delay of the default configuration.</summary>
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(5);

    private readonly WebApplicationFactory<Program> _factory;
    private readonly IsolatedDatabase? _database;
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public WorkerProtocolHarness(ForgeApiDatabaseFactory factory)
        : this(factory, database: null, configure: null)
    {
    }

    private WorkerProtocolHarness(ForgeApiDatabaseFactory factory, IsolatedDatabase? database, Action<IWebHostBuilder>? configure)
    {
        _database = database;
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services => services.AddSingleton<IClock>(Clock));
            builder.UseSetting("Retry:Jitter", "0");
            if (database is not null)
            {
                builder.UseSetting("ConnectionStrings:Forge", database.ConnectionString);
            }

            configure?.Invoke(builder);
        });
        Client = new WorkerTestClient(_factory);
    }

    public ManualClock Clock { get; } = new(JobTestData.Now());

    public WorkerTestClient Client { get; }

    /// <summary>The database of the harness, when it has one of its own (<see cref="StartIsolatedAsync"/>).</summary>
    public IsolatedDatabase Database => _database ?? throw new InvalidOperationException("The harness works on the shared database.");

    /// <summary>The services of the host.</summary>
    public IServiceProvider Services => _factory.Services;

    /// <summary>An HTTP client of the REST API of the host.</summary>
    public HttpClient CreateHttpClient() => _factory.CreateClient();

    public static string NewJobType() => $"t{Guid.NewGuid():N}.outcome";

    /// <summary>
    /// A harness on a database of its own, migrated, for the operations on every job or worker of the database (the reaper,
    /// the liveness tracker): the jobs and workers of the other tests are out of their reach. The background tasks are not
    /// started unless <paramref name="configure"/> adds them.
    /// </summary>
    public static async Task<WorkerProtocolHarness> StartIsolatedAsync(ForgeApiDatabaseFactory factory, Action<IWebHostBuilder>? configure = null)
    {
        var database = await IsolatedDatabase.CreateAsync(factory);
        var harness = new WorkerProtocolHarness(factory, database, configure);
        await harness._factory.Services.MigrateForgeDatabaseAsync(harness._cancellationToken);
        return harness;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    /// <summary>Runs a pass of the lease reaper (<see cref="ReapExpiredLeases"/>) at the time of the clock; returns the expired leases.</summary>
    public async Task<List<ExpiredLease>> ReapAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReapExpiredLeases>().ExecuteAsync(_cancellationToken).ToListAsync(_cancellationToken);
    }

    /// <summary>Runs a pass of the liveness tracker (<see cref="MarkSilentWorkersOffline"/>) at the time of the clock; returns the ids of the workers marked offline.</summary>
    public async Task<List<string>> MarkSilentWorkersOfflineAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var offline = await scope.ServiceProvider.GetRequiredService<MarkSilentWorkersOffline>().ExecuteAsync(_cancellationToken);
        return [.. offline.Select(worker => worker.Id)];
    }

    /// <summary>Changes a stored job through the domain, as a use case would.</summary>
    public async Task UpdateJobAsync(string jobId, Action<Job> change)
    {
        var id = new JobId(Guid.Parse(jobId));
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        var job = await db.Jobs.SingleAsync(job => job.Id == id, _cancellationToken);
        change(job);
        await db.SaveChangesAsync(_cancellationToken);
    }

    /// <summary>Stores jobs already built (through the domain).</summary>
    public async Task SaveJobsAsync(IEnumerable<Job> jobs)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync(_cancellationToken);
    }

    /// <summary>Registers a new worker of the job type; returns its id.</summary>
    public async Task<string> RegisterAsync(string jobType)
    {
        var workerId = NewWorkerId();
        await Client.RegisterWorkerAsync(Request(workerId, [jobType], maxConcurrency: 10));
        return workerId;
    }

    /// <summary>Stores a queued job of the type, available now, with the timeout given (none by default); returns it as stored.</summary>
    public async Task<Job> SubmitAsync(string jobType, int maxAttempts = 3, TimeSpan? timeout = null)
    {
        var job = Job.Submit(
            JobType.Parse(jobType),
            JobTestData.Json("""{ "input": "artifact://in" }"""),
            maxAttempts,
            timeout,
            labels: null,
            ClientIds.Anonymous,
            idempotencyKey: null,
            Clock.UtcNow);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        db.Jobs.Add(job);
        await db.SaveChangesAsync(_cancellationToken);
        return job;
    }

    /// <summary>Leases the single job available to the worker.</summary>
    public async Task<LeasedJob> LeaseAsync(string workerId)
    {
        var response = await Client.LeaseJobsAsync(new LeaseJobsRequest { WorkerId = workerId, MaxJobs = 1 });
        return Assert.Single(response.Jobs);
    }

    /// <summary>A new worker of a new job type, leasing a new job of that type.</summary>
    public async Task<(string WorkerId, LeasedJob Job)> LeaseNewJobAsync(int maxAttempts = 3, TimeSpan? timeout = null)
    {
        var jobType = NewJobType();
        var workerId = await RegisterAsync(jobType);
        await SubmitAsync(jobType, maxAttempts, timeout);
        return (workerId, await LeaseAsync(workerId));
    }

    public async Task<Job> LoadJobAsync(string jobId)
    {
        var id = new JobId(Guid.Parse(jobId));
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == id, _cancellationToken);
    }

    /// <summary>Version of the job row: incremented by each stored change of the job (one per transition).</summary>
    public async Task<long> RowVersionAsync(string jobId)
    {
        var id = Guid.Parse(jobId);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Database
            .SqlQuery<long>($"""SELECT row_version AS "Value" FROM jobs WHERE id = {id}""")
            .SingleAsync(_cancellationToken);
    }

    public async Task<Worker> LoadWorkerAsync(string workerId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Workers.AsNoTracking().SingleAsync(worker => worker.Id == workerId, _cancellationToken);
    }
}

/// <summary>A clock that only moves when told to; starts at a given UTC time.</summary>
internal sealed class ManualClock(DateTimeOffset start) : IClock
{
    private long _ticks = start.UtcTicks;

    public DateTimeOffset UtcNow => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
}
