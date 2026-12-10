using Forge.Application.JobTypes;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace Forge.Application.Workers;

/// <summary>A worker registration, as received from the worker, not validated yet: <see cref="RegisterWorker"/> checks it.</summary>
/// <param name="WorkerId">Stable id of the worker.</param>
/// <param name="JobTypes">Job types the worker can execute.</param>
/// <param name="MaxConcurrency">Maximum number of jobs executed concurrently.</param>
/// <param name="Version">Version of the worker binary.</param>
/// <param name="Labels">Free key/value pairs (zone, os…).</param>
public sealed record RegisterWorkerCommand(
    string? WorkerId,
    IReadOnlyList<string?>? JobTypes,
    long MaxConcurrency,
    string? Version,
    IReadOnlyDictionary<string, string?>? Labels);

/// <summary>Outcome of <see cref="RegisterWorker"/>.</summary>
public abstract record RegisterWorkerResult;

/// <summary>
/// The worker is registered, <see cref="WorkerStatus.Online"/>, with the lease and heartbeat timing it must follow.
/// <paramref name="UnknownJobTypes"/> lists its job types missing from the catalogue, in its order: no job of these
/// types is ever submitted, but the worker is registered all the same (F014).
/// </summary>
public sealed record WorkerRegistered(
    Worker Worker,
    TimeSpan LeaseDuration,
    TimeSpan HeartbeatInterval,
    IReadOnlyList<JobType> UnknownJobTypes) : RegisterWorkerResult;

/// <summary>The registration is invalid: messages by field name (as in the worker protocol).</summary>
public sealed record WorkerRegistrationInvalid(IReadOnlyDictionary<string, string[]> Errors) : RegisterWorkerResult;

/// <summary>
/// Use case: registers a worker and its capabilities (F009). Creates the worker, or updates a known one
/// (a restarted worker registers again under the same id): either way it is Online afterwards.
/// Its job types missing from the catalogue are reported, not refused (F014).
/// </summary>
public sealed class RegisterWorker(IForgeDbContext db, IClock clock, WorkerSettings settings, JobTypeCatalog catalog)
{
    /// <summary>Field names of the errors, as in the worker protocol (<c>RegisterWorkerRequest</c>).</summary>
    public static class Fields
    {
        public const string WorkerId = "worker_id";
        public const string JobTypes = "job_types";
        public const string MaxConcurrency = "max_concurrency";
        public const string Labels = "labels";
    }

    public async Task<RegisterWorkerResult> ExecuteAsync(RegisterWorkerCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new ValidationErrors();
        var registration = Validate(command, errors);
        if (registration is null)
        {
            return new WorkerRegistrationInvalid(errors.ToDictionary());
        }

        var worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == registration.WorkerId, cancellationToken);
        if (worker is not null)
        {
            registration.ApplyTo(worker, clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            return Registered(worker);
        }

        worker = registration.Create(clock.UtcNow);
        db.Workers.Add(worker);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Most likely a concurrent registration of the same id inserted it first: register again over it.
            db.Workers.Entry(worker).State = EntityState.Detached;
            worker = await db.Workers.SingleOrDefaultAsync(w => w.Id == registration.WorkerId, cancellationToken);
            if (worker is null)
            {
                throw;
            }

            registration.ApplyTo(worker, clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
        }

        return Registered(worker);
    }

    private WorkerRegistered Registered(Worker worker) =>
        new(worker, settings.LeaseDuration, settings.HeartbeatInterval, [.. worker.JobTypes.Where(type => !catalog.Contains(type))]);

    private static Registration? Validate(RegisterWorkerCommand command, ValidationErrors errors)
    {
        if (!Worker.IsValidId(command.WorkerId))
        {
            errors.Add(Fields.WorkerId, $"The worker id must have 1 to {Worker.MaxIdLength} printable ASCII characters, not only spaces.");
        }

        var jobTypes = new List<JobType>();
        if (command.JobTypes is null || command.JobTypes.Count == 0)
        {
            errors.Add(Fields.JobTypes, "A worker must declare at least one job type.");
        }
        else
        {
            foreach (var value in command.JobTypes)
            {
                if (JobType.TryParse(value, out var jobType))
                {
                    jobTypes.Add(jobType);
                }
                else
                {
                    errors.Add(Fields.JobTypes, $"The job type '{value}' must be formatted 'domain.action[.vN]' in lower case, in at most {JobType.MaxLength} characters.");
                }
            }
        }

        if (command.MaxConcurrency is < 1 or > int.MaxValue)
        {
            errors.Add(Fields.MaxConcurrency, $"The maximum concurrency must be between 1 and {int.MaxValue}.");
        }

        var labels = LabelRules.Validate(command.Labels, Fields.Labels, errors);

        return errors.Count == 0
            ? new Registration(command.WorkerId!, jobTypes, (int)command.MaxConcurrency, command.Version ?? string.Empty, labels)
            : null;
    }

    /// <summary>A valid registration.</summary>
    private sealed record Registration(
        string WorkerId,
        IReadOnlyList<JobType> JobTypes,
        int MaxConcurrency,
        string Version,
        IReadOnlyDictionary<string, string>? Labels)
    {
        public Worker Create(DateTimeOffset now) => Worker.Register(WorkerId, JobTypes, MaxConcurrency, Version, Labels, now);

        public void ApplyTo(Worker worker, DateTimeOffset now) => worker.Reregister(JobTypes, MaxConcurrency, Version, Labels, now);
    }
}
