using System.Diagnostics.CodeAnalysis;
using Forge.Domain.Jobs;

namespace Forge.Domain.Workers;

/// <summary>
/// Worker process of the Execution Plane, known by the job types it can execute (its capabilities, ADR-0011).
/// Identified by the stable <see cref="Id"/> it chooses; a restarted worker registers again under the same id.
/// </summary>
public sealed class Worker
{
    /// <summary>Maximum length of a worker id.</summary>
    public const int MaxIdLength = 128;

    // Used by EF Core; the other properties are set by their private setters.
    private Worker(string id) => Id = id;

    public string Id { get; }

    /// <summary>Job types the worker can execute, without duplicates, in the order it declared them; never empty.</summary>
    public IReadOnlyList<JobType> JobTypes { get; private set; } = [];

    /// <summary>Maximum number of jobs the worker executes concurrently, at least 1.</summary>
    public int MaxConcurrency { get; private set; }

    /// <summary>Version of the worker binary, as declared by it; may be empty.</summary>
    public string Version { get; private set; } = string.Empty;

    /// <summary>Free key/value pairs declared by the worker (zone, os…); null when it declared none.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; private set; }

    public WorkerStatus Status { get; private set; }

    /// <summary>Time of the latest registration, that is of the latest start of the worker.</summary>
    public DateTimeOffset RegisteredAt { get; private set; }

    /// <summary>Latest sign of life of the worker: its latest registration or heartbeat.</summary>
    public DateTimeOffset LastHeartbeatAt { get; private set; }

    /// <summary>A worker id has 1 to <see cref="MaxIdLength"/> printable ASCII characters, not only spaces.</summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) =>
        id is { Length: > 0 and <= MaxIdLength }
        && !string.IsNullOrWhiteSpace(id)
        && id.All(c => c is >= ' ' and <= '~');

    /// <summary>Records a worker registering for the first time: <see cref="WorkerStatus.Online"/>.</summary>
    public static Worker Register(
        string id,
        IEnumerable<JobType> jobTypes,
        int maxConcurrency,
        string version,
        IReadOnlyDictionary<string, string>? labels,
        DateTimeOffset now)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"A worker id must have 1 to {MaxIdLength} printable ASCII characters, not only spaces.", nameof(id));
        }

        var worker = new Worker(id);
        worker.Reregister(jobTypes, maxConcurrency, version, labels, now);
        return worker;
    }

    /// <summary>
    /// Records a new registration of a known worker, typically after a restart: replaces its capabilities,
    /// concurrency, version and labels, and puts it back <see cref="WorkerStatus.Online"/>.
    /// </summary>
    public void Reregister(
        IEnumerable<JobType> jobTypes,
        int maxConcurrency,
        string version,
        IReadOnlyDictionary<string, string>? labels,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(jobTypes);
        JobType[] types = [.. jobTypes.Distinct()];
        if (types.Length == 0 || types.Any(type => type is null))
        {
            throw new ArgumentException("A worker must declare at least one job type, none null.", nameof(jobTypes));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ArgumentNullException.ThrowIfNull(version);
        var copy = CopyLabels(labels);
        Time.EnsureUtc(now, nameof(now));

        JobTypes = types;
        MaxConcurrency = maxConcurrency;
        Version = version;
        Labels = copy;
        Status = WorkerStatus.Online;
        RegisteredAt = now;
        LastHeartbeatAt = now;
    }

    /// <summary>Records a heartbeat of the worker: its latest sign of life. Never moves <see cref="LastHeartbeatAt"/> back.</summary>
    public void RecordHeartbeat(DateTimeOffset now)
    {
        Time.EnsureUtc(now, nameof(now));
        if (now > LastHeartbeatAt)
        {
            LastHeartbeatAt = now;
        }
    }

    /// <summary>
    /// The worker announced that it stops: <see cref="WorkerStatus.Offline"/>. Its leases are not released:
    /// they expire. Deregistering an offline worker changes nothing.
    /// </summary>
    public void Deregister() => Status = WorkerStatus.Offline;

    /// <summary>
    /// The worker announced that it drains (F022): <see cref="WorkerStatus.Online"/> or <see cref="WorkerStatus.Draining"/>
    /// → <see cref="WorkerStatus.Draining"/>. It is leased no more jobs and finishes the ones it holds, under their leases.
    /// Returns false, without change, for an <see cref="WorkerStatus.Offline"/> worker: it must register again.
    /// </summary>
    public bool Drain()
    {
        if (Status == WorkerStatus.Offline)
        {
            return false;
        }

        Status = WorkerStatus.Draining;
        return true;
    }

    /// <summary>
    /// The worker has sent no sign of life for longer than <paramref name="silence"/> (F016): <see cref="WorkerStatus.Online"/>
    /// or <see cref="WorkerStatus.Draining"/> → <see cref="WorkerStatus.Offline"/>. Its leases are not touched: they expire.
    /// Returns true when the worker went offline, false when it is still alive or already offline.
    /// </summary>
    public bool GoOfflineIfSilent(DateTimeOffset now, TimeSpan silence)
    {
        Time.EnsureUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(silence, TimeSpan.Zero);

        if (Status == WorkerStatus.Offline || now - LastHeartbeatAt <= silence)
        {
            return false;
        }

        Status = WorkerStatus.Offline;
        return true;
    }

    private static Dictionary<string, string>? CopyLabels(IReadOnlyDictionary<string, string>? labels)
    {
        if (labels is null || labels.Count == 0)
        {
            return null;
        }

        var copy = new Dictionary<string, string>(labels.Count, StringComparer.Ordinal);
        foreach (var (key, value) in labels)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(labels));
            ArgumentNullException.ThrowIfNull(value, nameof(labels));
            copy.Add(key, value);
        }

        return copy;
    }
}
