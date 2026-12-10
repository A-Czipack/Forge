using Forge.Api.Tests.Jobs;
using Forge.Contracts.V1;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Forge.Infrastructure.Persistence;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests.Workers;

/// <summary>
/// <c>RegisterWorker</c> and <c>DeregisterWorker</c> (F009) through a .NET gRPC client, against PostgreSQL.
/// Each test registers workers of its own ids.
/// </summary>
public sealed class WorkerGrpcServiceTests(ForgeApiDatabaseFactory factory) : IDisposable
{
    private readonly WorkerTestClient _client = new(factory);
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Register_reregister_with_other_capabilities_then_deregister_store_each_state()
    {
        var id = NewWorkerId();

        var before = JobTestData.Now();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"], maxConcurrency: 4, version: "1.0.0", ("zone", "eu-west")));
        var registered = await LoadAsync(id);
        Assert.Equal(["csv.transform"], registered.JobTypes.Select(type => type.Value));
        Assert.Equal(4, registered.MaxConcurrency);
        Assert.Equal("1.0.0", registered.Version);
        Assert.Equal(new Dictionary<string, string> { ["zone"] = "eu-west" }, registered.Labels);
        Assert.Equal(WorkerStatus.Online, registered.Status);
        Assert.InRange(registered.RegisteredAt, before, JobTestData.Now());
        Assert.Equal(registered.RegisteredAt, registered.LastHeartbeatAt);

        await _client.RegisterWorkerAsync(Request(id, ["sql.query", "csv.transform"], maxConcurrency: 8, version: "2.0.0"));
        var reregistered = await LoadAsync(id);
        Assert.Equal(["sql.query", "csv.transform"], reregistered.JobTypes.Select(type => type.Value));
        Assert.Equal(8, reregistered.MaxConcurrency);
        Assert.Equal("2.0.0", reregistered.Version);
        Assert.Null(reregistered.Labels);
        Assert.Equal(WorkerStatus.Online, reregistered.Status);
        Assert.True(reregistered.RegisteredAt >= registered.RegisteredAt);
        Assert.Equal(reregistered.RegisteredAt, reregistered.LastHeartbeatAt);

        await _client.DeregisterWorkerAsync(id);
        var deregistered = await LoadAsync(id);
        Assert.Equal(WorkerStatus.Offline, deregistered.Status);
        Assert.Equivalent(reregistered.JobTypes, deregistered.JobTypes, strict: true);
        Assert.Equal(reregistered.RegisteredAt, deregistered.RegisteredAt);
    }

    [Fact]
    public async Task Registration_returns_the_configured_lease_duration_and_heartbeat_interval()
    {
        var response = await _client.RegisterWorkerAsync(Request(NewWorkerId(), ["csv.transform"]));

        Assert.Equal(Duration.FromTimeSpan(TimeSpan.FromSeconds(30)), response.LeaseDuration);
        Assert.Equal(Duration.FromTimeSpan(TimeSpan.FromSeconds(10)), response.HeartbeatInterval);
        Assert.Empty(response.UnknownJobTypes);
    }

    [Fact]
    public async Task A_worker_declaring_foo_bar_is_registered_and_told_that_foo_bar_is_not_in_the_catalogue()
    {
        var id = NewWorkerId();

        var response = await _client.RegisterWorkerAsync(Request(id, ["foo.bar"]));

        Assert.Equal(["foo.bar"], response.UnknownJobTypes);
        var worker = await LoadAsync(id);
        Assert.Equal(WorkerStatus.Online, worker.Status);
        Assert.Equal(["foo.bar"], worker.JobTypes.Select(type => type.Value));
    }

    [Fact]
    public async Task Only_the_job_types_missing_from_the_catalogue_are_returned_in_the_declared_order_without_duplicates()
    {
        var id = NewWorkerId();

        var response = await _client.RegisterWorkerAsync(
            Request(id, ["sql.query", "csv.transform", "foo.bar", "sql.query", TestJobTypes.Other]));

        Assert.Equal(["sql.query", "foo.bar"], response.UnknownJobTypes);

        // A registration again reports them again: the catalogue may have changed meanwhile.
        var again = await _client.RegisterWorkerAsync(Request(id, ["csv.transform", "foo.bar"]));
        Assert.Equal(["foo.bar"], again.UnknownJobTypes);
    }

    [Fact]
    public async Task The_lease_duration_and_heartbeat_interval_come_from_the_configuration()
    {
        await using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workers:LeaseDuration", "00:01:00");
            builder.UseSetting("Workers:HeartbeatInterval", "00:00:15");
        });
        using var client = new WorkerTestClient(configured);

        var response = await client.RegisterWorkerAsync(Request(NewWorkerId(), ["csv.transform"]));

        Assert.Equal(Duration.FromTimeSpan(TimeSpan.FromMinutes(1)), response.LeaseDuration);
        Assert.Equal(Duration.FromTimeSpan(TimeSpan.FromSeconds(15)), response.HeartbeatInterval);
    }

    [Fact]
    public async Task A_deregistered_worker_registering_again_is_back_online()
    {
        var id = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"]));
        await _client.DeregisterWorkerAsync(id);

        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"]));

        Assert.Equal(WorkerStatus.Online, (await LoadAsync(id)).Status);
    }

    [Fact]
    public async Task Duplicate_job_types_are_stored_once()
    {
        var id = NewWorkerId();

        await _client.RegisterWorkerAsync(Request(id, ["csv.transform", "sql.query", "csv.transform"]));

        Assert.Equal(["csv.transform", "sql.query"], (await LoadAsync(id)).JobTypes.Select(type => type.Value));
    }

    [Fact]
    public async Task Concurrent_registrations_of_a_new_worker_all_succeed_and_store_one_worker()
    {
        var id = NewWorkerId();

        await Task.WhenAll(Enumerable.Range(1, 10).Select(i =>
            _client.RegisterWorkerAsync(Request(id, ["csv.transform"], maxConcurrency: (uint)i))));

        var worker = await LoadAsync(id);
        Assert.InRange(worker.MaxConcurrency, 1, 10);
        Assert.Equal(WorkerStatus.Online, worker.Status);
    }

    [Fact]
    public async Task Registering_without_job_types_is_invalid_and_stores_nothing()
    {
        var id = NewWorkerId();

        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.RegisterWorkerAsync(Request(id, [])));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("job_types", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Null(await FindAsync(id));
    }

    [Fact]
    public async Task Reregistering_without_job_types_is_invalid_and_keeps_the_worker_as_it_was()
    {
        var id = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"], maxConcurrency: 4));
        var registered = await LoadAsync(id);

        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.RegisterWorkerAsync(Request(id, [], maxConcurrency: 8)));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Equivalent(registered, await LoadAsync(id), strict: true);
    }

    /// <summary>Invalid registrations by case name, with the field the error must name.</summary>
    private static readonly Dictionary<string, (string Field, RegisterWorkerRequest Request)> _invalidRegistrations = new()
    {
        ["empty id"] = ("worker_id", Request("", ["csv.transform"])),
        ["blank id"] = ("worker_id", Request("   ", ["csv.transform"])),
        ["id too long"] = ("worker_id", Request(new string('w', Worker.MaxIdLength + 1), ["csv.transform"])),
        ["non-ASCII id"] = ("worker_id", Request("wörker", ["csv.transform"])),
        ["job type in upper case"] = ("job_types", Request("worker-invalid", ["CSV.transform"])),
        ["job type without action"] = ("job_types", Request("worker-invalid", ["csv.transform", "csv"])),
        ["empty job type"] = ("job_types", Request("worker-invalid", [""])),
        ["no concurrency"] = ("max_concurrency", Request("worker-invalid", ["csv.transform"], maxConcurrency: 0)),
        ["concurrency above int"] = ("max_concurrency", Request("worker-invalid", ["csv.transform"], maxConcurrency: uint.MaxValue)),
        ["21 labels"] = ("labels", Request("worker-invalid", ["csv.transform"], labels: [.. Enumerable.Range(0, 21).Select(i => ($"k{i}", "v"))])),
        ["label key too long"] = ("labels", Request("worker-invalid", ["csv.transform"], labels: (new string('k', 64), "v"))),
        ["label value too long"] = ("labels", Request("worker-invalid", ["csv.transform"], labels: ("zone", new string('v', 257)))),
        ["blank label key"] = ("labels", Request("worker-invalid", ["csv.transform"], labels: (" ", "v"))),
    };

    public static TheoryData<string> InvalidRegistrations => [.. _invalidRegistrations.Keys];

    [Theory]
    [MemberData(nameof(InvalidRegistrations))]
    public async Task An_invalid_registration_is_INVALID_ARGUMENT_naming_the_field(string @case)
    {
        var (field, request) = _invalidRegistrations[@case];

        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.RegisterWorkerAsync(request));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains($"{field}: ", exception.Status.Detail, StringComparison.Ordinal);
        Assert.Null(await FindAsync(request.WorkerId));
    }

    [Fact]
    public async Task Every_invalid_field_is_reported_at_once()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() =>
            _client.RegisterWorkerAsync(Request("", [], maxConcurrency: 0, labels: (" ", "v"))));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.All(
            ["worker_id: ", "job_types: ", "max_concurrency: ", "labels: "],
            field => Assert.Contains(field, exception.Status.Detail, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_version_and_labels_are_optional()
    {
        var id = NewWorkerId();

        await _client.RegisterWorkerAsync(new RegisterWorkerRequest { WorkerId = id, JobTypes = { "csv.transform" }, MaxConcurrency = 1 });

        var worker = await LoadAsync(id);
        Assert.Equal(string.Empty, worker.Version);
        Assert.Null(worker.Labels);
    }

    [Fact]
    public async Task Deregistering_twice_succeeds_and_leaves_the_worker_offline()
    {
        var id = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"]));

        await _client.DeregisterWorkerAsync(id);
        await _client.DeregisterWorkerAsync(id);

        Assert.Equal(WorkerStatus.Offline, (await LoadAsync(id)).Status);
    }

    [Fact]
    public async Task Deregistering_an_unknown_worker_is_NOT_FOUND()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.DeregisterWorkerAsync(NewWorkerId()));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task Deregistering_without_a_worker_id_is_INVALID_ARGUMENT()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() => _client.DeregisterWorkerAsync(""));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Contains("worker_id: ", exception.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deregistering_does_not_release_the_leases_of_the_worker()
    {
        var id = NewWorkerId();
        await _client.RegisterWorkerAsync(Request(id, ["csv.transform"]));
        var job = JobTestData.NewJob();
        JobTestData.Apply(job.Lease(id, JobTestData.Now(), JobTestData.LeaseDuration));
        var lease = job.CurrentLease!;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            db.Jobs.Add(job);
            await db.SaveChangesAsync(_cancellationToken);
        }

        await _client.DeregisterWorkerAsync(id);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
            var loaded = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == job.Id, _cancellationToken);
            Assert.Equal(JobStatus.Running, loaded.Status);
            Assert.Equal(lease, loaded.CurrentLease);
            Assert.Equal(AttemptOutcome.Running, Assert.Single(loaded.Attempts).Outcome);
        }
    }

    internal static string NewWorkerId() => $"worker-{Guid.NewGuid():N}";

    internal static RegisterWorkerRequest Request(
        string workerId,
        string[] jobTypes,
        uint maxConcurrency = 2,
        string version = "1.0.0",
        params (string Key, string Value)[] labels)
    {
        var request = new RegisterWorkerRequest { WorkerId = workerId, MaxConcurrency = maxConcurrency, Version = version };
        request.JobTypes.Add(jobTypes);
        foreach (var (key, value) in labels)
        {
            request.Labels.Add(key, value);
        }

        return request;
    }

    private async Task<Worker?> FindAsync(string id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();
        return await db.Workers.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, _cancellationToken);
    }

    private async Task<Worker> LoadAsync(string id) =>
        await FindAsync(id) ?? throw new Xunit.Sdk.XunitException($"Worker {id} is not stored.");
}
