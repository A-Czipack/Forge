using Forge.Domain.Jobs;
using Forge.Domain.Workers;

namespace Forge.Domain.Tests.Workers;

public sealed class WorkerTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
    private static readonly JobType _csv = JobType.Parse("csv.transform");
    private static readonly JobType _sql = JobType.Parse("sql.query");

    [Fact]
    public void A_registered_worker_is_online_with_its_capabilities_and_seen_at_registration()
    {
        var labels = new Dictionary<string, string> { ["zone"] = "eu-west" };

        var worker = Worker.Register("worker-1", [_csv, _sql], 4, "1.2.0", labels, _now);

        Assert.Equal("worker-1", worker.Id);
        Assert.Equal([_csv, _sql], worker.JobTypes);
        Assert.Equal(4, worker.MaxConcurrency);
        Assert.Equal("1.2.0", worker.Version);
        Assert.Equal(labels, worker.Labels);
        Assert.Equal(WorkerStatus.Online, worker.Status);
        Assert.Equal(_now, worker.RegisteredAt);
        Assert.Equal(_now, worker.LastHeartbeatAt);
    }

    [Fact]
    public void Duplicate_job_types_are_merged_in_declaration_order()
    {
        var worker = Worker.Register("worker-1", [_sql, _csv, _sql], 1, "", null, _now);

        Assert.Equal([_sql, _csv], worker.JobTypes);
    }

    [Fact]
    public void No_labels_and_empty_labels_are_both_none()
    {
        Assert.Null(Worker.Register("worker-1", [_csv], 1, "", null, _now).Labels);
        Assert.Null(Worker.Register("worker-1", [_csv], 1, "", new Dictionary<string, string>(), _now).Labels);
    }

    [Fact]
    public void The_labels_are_copied()
    {
        var labels = new Dictionary<string, string> { ["zone"] = "eu-west" };
        var worker = Worker.Register("worker-1", [_csv], 1, "", labels, _now);

        labels["zone"] = "us-east";

        Assert.Equal("eu-west", worker.Labels!["zone"]);
    }

    [Fact]
    public void A_new_registration_replaces_the_declaration_and_puts_the_worker_back_online()
    {
        var worker = Worker.Register("worker-1", [_csv], 4, "1.0.0", new Dictionary<string, string> { ["zone"] = "a" }, _now);
        worker.Deregister();
        var later = _now.AddMinutes(5);

        worker.Reregister([_sql], 8, "2.0.0", labels: null, later);

        Assert.Equal("worker-1", worker.Id);
        Assert.Equal([_sql], worker.JobTypes);
        Assert.Equal(8, worker.MaxConcurrency);
        Assert.Equal("2.0.0", worker.Version);
        Assert.Null(worker.Labels);
        Assert.Equal(WorkerStatus.Online, worker.Status);
        Assert.Equal(later, worker.RegisteredAt);
        Assert.Equal(later, worker.LastHeartbeatAt);
    }

    [Fact]
    public void A_deregistered_worker_is_offline_and_keeps_its_declaration()
    {
        var worker = Worker.Register("worker-1", [_csv], 4, "1.0.0", null, _now);

        worker.Deregister();
        worker.Deregister();

        Assert.Equal(WorkerStatus.Offline, worker.Status);
        Assert.Equal([_csv], worker.JobTypes);
        Assert.Equal(_now, worker.RegisteredAt);
        Assert.Equal(_now, worker.LastHeartbeatAt);
    }

    [Fact]
    public void An_online_worker_drains_and_draining_again_changes_nothing()
    {
        var worker = Worker.Register("worker-1", [_csv], 4, "1.0.0", null, _now);

        Assert.True(worker.Drain());
        Assert.Equal(WorkerStatus.Draining, worker.Status);

        Assert.True(worker.Drain());
        Assert.Equal(WorkerStatus.Draining, worker.Status);
        Assert.Equal([_csv], worker.JobTypes);
        Assert.Equal(_now, worker.LastHeartbeatAt);
    }

    [Fact]
    public void An_offline_worker_does_not_drain()
    {
        var worker = Worker.Register("worker-1", [_csv], 4, "1.0.0", null, _now);
        worker.Deregister();

        Assert.False(worker.Drain());
        Assert.Equal(WorkerStatus.Offline, worker.Status);
    }

    [Fact]
    public void A_draining_worker_goes_offline_when_it_deregisters_and_online_when_it_registers_again()
    {
        var worker = Worker.Register("worker-1", [_csv], 4, "1.0.0", null, _now);
        worker.Drain();

        worker.Reregister([_csv], 4, "1.0.0", null, _now.AddMinutes(1));
        Assert.Equal(WorkerStatus.Online, worker.Status);

        worker.Drain();
        worker.Deregister();
        Assert.Equal(WorkerStatus.Offline, worker.Status);
    }

    [Fact]
    public void A_silent_draining_worker_goes_offline()
    {
        var worker = Worker.Register("worker-1", [_csv], 1, "", null, _now);
        worker.Drain();

        Assert.True(worker.GoOfflineIfSilent(_now.AddMinutes(1), TimeSpan.FromSeconds(30)));
        Assert.Equal(WorkerStatus.Offline, worker.Status);
    }

    [Theory]
    [InlineData("worker-1", true)]
    [InlineData("host.example:42/worker #1", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("worker\t1", false)]
    [InlineData("wörker", false)]
    public void A_worker_id_has_printable_ascii_characters(string id, bool valid) =>
        Assert.Equal(valid, Worker.IsValidId(id));

    [Fact]
    public void A_worker_id_has_at_most_128_characters()
    {
        Assert.True(Worker.IsValidId(new string('w', Worker.MaxIdLength)));
        Assert.False(Worker.IsValidId(new string('w', Worker.MaxIdLength + 1)));
        Assert.False(Worker.IsValidId(null));
    }

    [Fact]
    public void A_heartbeat_is_the_latest_sign_of_life_and_never_moves_it_back()
    {
        var worker = Worker.Register("worker-1", [_csv], 1, "", null, _now);

        worker.RecordHeartbeat(_now.AddSeconds(10));
        Assert.Equal(_now.AddSeconds(10), worker.LastHeartbeatAt);
        Assert.Equal(_now, worker.RegisteredAt);
        Assert.Equal(WorkerStatus.Online, worker.Status);

        worker.RecordHeartbeat(_now.AddSeconds(5));
        Assert.Equal(_now.AddSeconds(10), worker.LastHeartbeatAt);

        Assert.Throws<ArgumentException>(() => worker.RecordHeartbeat(_now.AddSeconds(20).ToOffset(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void A_worker_silent_for_longer_than_the_limit_goes_offline_once()
    {
        var silence = TimeSpan.FromSeconds(30);
        var worker = Worker.Register("worker-1", [_csv], 1, "", null, _now);
        worker.RecordHeartbeat(_now.AddSeconds(10));

        Assert.False(worker.GoOfflineIfSilent(_now.AddSeconds(40), silence));
        Assert.Equal(WorkerStatus.Online, worker.Status);

        Assert.True(worker.GoOfflineIfSilent(_now.AddSeconds(40).AddTicks(1), silence));
        Assert.Equal(WorkerStatus.Offline, worker.Status);
        Assert.Equal(_now.AddSeconds(10), worker.LastHeartbeatAt);

        Assert.False(worker.GoOfflineIfSilent(_now.AddMinutes(5), silence));
        Assert.Equal(WorkerStatus.Offline, worker.Status);
    }

    [Fact]
    public void A_silent_worker_registering_again_is_back_online()
    {
        var worker = Worker.Register("worker-1", [_csv], 1, "", null, _now);
        Assert.True(worker.GoOfflineIfSilent(_now.AddMinutes(1), TimeSpan.FromSeconds(30)));

        worker.Reregister([_csv], 1, "", null, _now.AddMinutes(2));

        Assert.Equal(WorkerStatus.Online, worker.Status);
        Assert.False(worker.GoOfflineIfSilent(_now.AddMinutes(2).AddSeconds(30), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void GoOfflineIfSilent_guards_its_arguments()
    {
        var worker = Worker.Register("worker-1", [_csv], 1, "", null, _now);

        Assert.Throws<ArgumentOutOfRangeException>(() => worker.GoOfflineIfSilent(_now.AddMinutes(1), TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => worker.GoOfflineIfSilent(_now.AddMinutes(1).ToOffset(TimeSpan.FromHours(1)), TimeSpan.FromSeconds(30)));
        Assert.Equal(WorkerStatus.Online, worker.Status);
    }

    [Fact]
    public void Registration_guards_its_arguments()
    {
        Assert.Throws<ArgumentException>(() => Worker.Register("", [_csv], 1, "", null, _now));
        Assert.Throws<ArgumentException>(() => Worker.Register("worker-1", [], 1, "", null, _now));
        Assert.Throws<ArgumentOutOfRangeException>(() => Worker.Register("worker-1", [_csv], 0, "", null, _now));
        Assert.Throws<ArgumentNullException>(() => Worker.Register("worker-1", [_csv], 1, null!, null, _now));
        Assert.Throws<ArgumentException>(() => Worker.Register("worker-1", [_csv], 1, "", new Dictionary<string, string> { [" "] = "x" }, _now));
        Assert.Throws<ArgumentException>(() => Worker.Register("worker-1", [_csv], 1, "", null, _now.ToOffset(TimeSpan.FromHours(1))));
    }
}
