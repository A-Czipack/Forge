using Forge.Api.Tests.Jobs;
using Forge.Application;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Forge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Forge.Api.Tests.Workers.WorkerGrpcServiceTests;
using Job = Forge.Domain.Jobs.Job;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// Forge.Api on the shared database, with a <see cref="ManualClock"/> in place of the system clock, so that the tests
/// of the worker protocol move time forward (lease expiry) without waiting. Each test uses its own job types and worker ids.
/// </summary>
internal sealed class WorkerProtocolHarness : IAsyncDisposable
{
    /// <summary>Lease duration of the default configuration.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    private readonly WebApplicationFactory<Program> _factory;
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public WorkerProtocolHarness(ForgeApiDatabaseFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IClock>(Clock)));
        Client = new WorkerTestClient(_factory);
    }

    public ManualClock Clock { get; } = new(JobTestData.Now());

    public WorkerTestClient Client { get; }

    public static string NewJobType() => $"t{Guid.NewGuid():N}.outcome";

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
    }

    /// <summary>Registers a new worker of the job type; returns its id.</summary>
    public async Task<string> RegisterAsync(string jobType)
    {
        var workerId = NewWorkerId();
        await Client.RegisterWorkerAsync(Request(workerId, [jobType], maxConcurrency: 10));
        return workerId;
    }

    /// <summary>Stores a queued job of the type, available now; returns it as stored.</summary>
    public async Task<Job> SubmitAsync(string jobType, int maxAttempts = 3)
    {
        var job = Job.Submit(
            JobType.Parse(jobType),
            JobTestData.Json("""{ "input": "artifact://in" }"""),
            maxAttempts,
            timeout: null,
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
    public async Task<(string WorkerId, LeasedJob Job)> LeaseNewJobAsync(int maxAttempts = 3)
    {
        var jobType = NewJobType();
        var workerId = await RegisterAsync(jobType);
        await SubmitAsync(jobType, maxAttempts);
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
