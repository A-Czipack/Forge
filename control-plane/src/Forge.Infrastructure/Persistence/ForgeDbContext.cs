using Forge.Application;
using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;
using Forge.Domain.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Forge.Infrastructure.Persistence;

/// <summary>
/// EF Core model of the Control Plane database (docs/architecture/data-model.md), mapping the
/// domain directly (ADR-0014). Tables and columns are in snake_case; the migrations in
/// <c>Persistence/Migrations</c> are the reference schema.
/// </summary>
public sealed class ForgeDbContext(DbContextOptions<ForgeDbContext> options) : DbContext(options), IForgeDbContext
{
    /// <summary>Shadow optimistic concurrency token of <c>jobs</c>: 1 on insert, incremented by every update.</summary>
    internal const string RowVersion = "RowVersion";

    /// <summary>
    /// PostgreSQL notification channel of the job queue: every inserted job emits a notification on it,
    /// whose payload is its job type, to wake up the lease requests waiting for that type (F010).
    /// </summary>
    public const string JobsChannel = "forge_jobs";

    private static readonly string[] _jobStatuses = ["Queued", "Running", "Succeeded", "Failed", "Cancelled"];
    private static readonly string[] _attemptOutcomes = ["Running", "Succeeded", "Retryable", "Fatal", "Cancelled", "LeaseExpired", "Timeout"];
    private static readonly string[] _workerStatuses = ["Online", "Draining", "Offline"];

    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<Artifact> Artifacts => Set<Artifact>();

    public DbSet<Worker> Workers => Set<Worker>();

    /// <summary>Provider options shared by the application and the design-time tooling.</summary>
    public static void Configure(DbContextOptionsBuilder options, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        options
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention();
    }

    /// <summary>
    /// Saves the changes; when new jobs are inserted, also emits <c>NOTIFY forge_jobs, '&lt;job_type&gt;'</c>
    /// in the same transaction, so that PostgreSQL delivers it only once the jobs are committed.
    /// </summary>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        UpdateRowVersions();
        var queuedTypes = AddedJobTypes();
        if (queuedTypes.Count == 0)
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        var transaction = Database.CurrentTransaction is null ? Database.BeginTransaction() : null;
        try
        {
            var count = base.SaveChanges(acceptAllChangesOnSuccess: false);
            foreach (var jobType in queuedTypes)
            {
                Database.ExecuteSql($"SELECT pg_notify({JobsChannel}, {jobType})");
            }

            transaction?.Commit();
            if (acceptAllChangesOnSuccess)
            {
                ChangeTracker.AcceptAllChanges();
            }

            return count;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    /// <inheritdoc cref="SaveChanges(bool)"/>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        UpdateRowVersions();
        var queuedTypes = AddedJobTypes();
        if (queuedTypes.Count == 0)
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        var transaction = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
            foreach (var jobType in queuedTypes)
            {
                await Database.ExecuteSqlAsync($"SELECT pg_notify({JobsChannel}, {jobType})", cancellationToken);
            }

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            if (acceptAllChangesOnSuccess)
            {
                ChangeTracker.AcceptAllChanges();
            }

            return count;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<JobId>().HaveConversion<JobIdConverter>();
        configurationBuilder.Properties<ArtifactId>().HaveConversion<ArtifactIdConverter>();
        configurationBuilder.Properties<LeaseId>().HaveConversion<LeaseIdConverter>();
        configurationBuilder.Properties<JobType>().HaveConversion<JobTypeConverter>();
        configurationBuilder.Properties<JobStatus>().HaveConversion<string>();
        configurationBuilder.Properties<AttemptOutcome>().HaveConversion<string>();
        configurationBuilder.Properties<WorkerStatus>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureJobs(modelBuilder.Entity<Job>());
        ConfigureAttempts(modelBuilder.Entity<Attempt>());
        ConfigureWorkers(modelBuilder.Entity<Worker>());
        ConfigureArtifacts(modelBuilder.Entity<Artifact>());
    }

    private static void ConfigureJobs(EntityTypeBuilder<Job> job)
    {
        job.ToTable("jobs", table =>
        {
            table.HasCheckConstraint("ck_jobs_status", InList("status", _jobStatuses));
            table.HasCheckConstraint("ck_jobs_max_attempts", "max_attempts >= 1");
            table.HasCheckConstraint("ck_jobs_attempt_count", "attempt_count >= 0");
            table.HasCheckConstraint("ck_jobs_progress", "progress BETWEEN 0 AND 1");
        });

        // The table is updated at a high rate (lease, heartbeat, completion): vacuum it sooner
        // than the PostgreSQL defaults (0.2 / 0.1) to limit bloat (ADR-0006).
        job.HasStorageParameter("autovacuum_vacuum_scale_factor", 0.05)
            .HasStorageParameter("autovacuum_analyze_scale_factor", 0.02);

        job.HasKey(j => j.Id);
        job.Property(j => j.Id).ValueGeneratedNever();
        job.Property(j => j.Type).HasColumnName("job_type");
        job.Property(j => j.Status);
        job.Property(j => j.Payload).HasColumnType("jsonb");
        job.Property(j => j.Result).HasColumnType("jsonb");
        job.Property(j => j.AttemptCount);
        job.Property(j => j.MaxAttempts);
        job.Property(j => j.Timeout);
        job.Property(j => j.Labels)
            .HasColumnType("jsonb")
            .HasConversion((ValueConverter)new LabelsConverter(), new LabelsComparer());
        job.Property(j => j.AvailableAt);
        job.Property<LeaseId?>("_currentLeaseId").HasColumnName("current_lease_id");
        job.Property<DateTimeOffset?>("_leaseExpiresAt").HasColumnName("lease_expires_at");
        job.Property(j => j.CancelRequested);
        job.Property(j => j.IdempotencyKey);
        job.Property(j => j.ClientId);
        job.ComplexProperty(j => j.LastError, error =>
        {
            error.Property(e => e.Code).HasColumnName("last_error_code");
            error.Property(e => e.Message).HasColumnName("last_error_message");
        });

        // Progress (F021): written by the heartbeat with the lease extension, in the same update of the row.
        job.ComplexProperty(j => j.Progress, progress =>
        {
            progress.Property(p => p.Value).HasColumnName("progress");
            progress.Property(p => p.Message).HasColumnName("progress_message");
            progress.Property(p => p.UpdatedAt).HasColumnName("progress_updated_at");
        });
        job.Property(j => j.CreatedAt);
        job.Property(j => j.StartedAt);
        job.Property(j => j.FinishedAt);
        job.Property(j => j.RetryOf).HasColumnName("retry_of_job_id");
        job.Property<long>(RowVersion).IsConcurrencyToken();
        job.Ignore(j => j.CurrentLease);

        // Columns of the data model not carried by the domain yet: priority (F028) and
        // trace_context (F024). Left to their default (0 / null) until then.
        job.Property<int>("Priority");
        job.Property<string?>("TraceContext").HasColumnType("jsonb");

        // The aggregate is always loaded whole.
        job.HasMany(j => j.Attempts)
            .WithOne()
            .HasForeignKey("JobId")
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
        job.Navigation(j => j.Attempts)
            .HasField("_attempts")
            .UsePropertyAccessMode(PropertyAccessMode.Field)
            .AutoInclude();

        // Lease query (F010): small partial index on the queued jobs only.
        job.HasIndex(nameof(Job.Type), "Priority", nameof(Job.AvailableAt))
            .HasDatabaseName("ix_jobs_queued")
            .IsDescending(false, true, false)
            .HasFilter("status = 'Queued'");

        // Reaper (F016): running jobs by lease expiry.
        job.HasIndex("_leaseExpiresAt")
            .HasDatabaseName("ix_jobs_running_lease_expires_at")
            .HasFilter("status = 'Running'");

        // Idempotent submission (F006).
        job.HasIndex(j => new { j.ClientId, j.IdempotencyKey })
            .HasDatabaseName("ux_jobs_client_id_idempotency_key")
            .IsUnique()
            .HasFilter("idempotency_key IS NOT NULL");

        // Paginated lists (F007).
        job.HasIndex(j => j.CreatedAt)
            .HasDatabaseName("ix_jobs_created_at")
            .IsDescending();
        job.HasIndex(j => new { j.Status, j.CreatedAt })
            .HasDatabaseName("ix_jobs_status_created_at")
            .IsDescending(false, true);

        // Manual retry (F018): the retries of a job survive its purge (F029), unlinked.
        job.HasOne<Job>()
            .WithMany()
            .HasForeignKey(j => j.RetryOf)
            .HasConstraintName("fk_jobs_jobs_retry_of_job_id")
            .OnDelete(DeleteBehavior.SetNull);
        job.HasIndex(j => j.RetryOf).HasDatabaseName("ix_jobs_retry_of_job_id");
    }

    private static void ConfigureAttempts(EntityTypeBuilder<Attempt> attempt)
    {
        attempt.ToTable("job_attempts", table =>
        {
            table.HasCheckConstraint("ck_job_attempts_outcome", InList("outcome", _attemptOutcomes));
            table.HasCheckConstraint("ck_job_attempts_attempt", "attempt >= 1");
        });

        attempt.HasKey(a => a.LeaseId);
        attempt.Property(a => a.LeaseId).ValueGeneratedNever();
        attempt.Property(a => a.Number).HasColumnName("attempt");
        attempt.Property(a => a.WorkerId);
        attempt.Property(a => a.Outcome);
        attempt.ComplexProperty(a => a.Error, error =>
        {
            error.Property(e => e.Code).HasColumnName("error_code");
            error.Property(e => e.Message).HasColumnName("error_message");
        });
        attempt.Property(a => a.StartedAt);
        attempt.Property(a => a.FinishedAt);

        attempt.HasIndex("JobId", nameof(Attempt.Number))
            .HasDatabaseName("ux_job_attempts_job_id_attempt")
            .IsUnique();

        attempt.HasOne<Worker>()
            .WithMany()
            .HasForeignKey(nameof(Attempt.WorkerId))
            .HasConstraintName("fk_job_attempts_workers_worker_id")
            .OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureWorkers(EntityTypeBuilder<Worker> worker)
    {
        worker.ToTable("workers", table =>
        {
            table.HasCheckConstraint("ck_workers_status", InList("status", _workerStatuses));
            table.HasCheckConstraint("ck_workers_job_types", "cardinality(job_types) >= 1");
            table.HasCheckConstraint("ck_workers_max_concurrency", "max_concurrency >= 1");
        });

        worker.HasKey(w => w.Id);
        worker.Property(w => w.Id).ValueGeneratedNever();
        worker.PrimitiveCollection(w => w.JobTypes)
            .HasColumnType("text[]")
            .IsRequired()
            .ElementType(type => type.HasConversion<JobTypeConverter>());
        worker.Property(w => w.MaxConcurrency);
        worker.Property(w => w.Version);
        worker.Property(w => w.Labels)
            .HasColumnType("jsonb")
            .HasConversion((ValueConverter)new LabelsConverter(), new LabelsComparer());
        worker.Property(w => w.Status);
        worker.Property(w => w.RegisteredAt);
        worker.Property(w => w.LastHeartbeatAt);
    }

    private static void ConfigureArtifacts(EntityTypeBuilder<Artifact> artifact)
    {
        artifact.ToTable("artifacts", table =>
        {
            table.HasCheckConstraint("ck_artifacts_size_bytes", "size_bytes >= 0");
            table.HasCheckConstraint("ck_artifacts_sha256", "sha256 ~ '^[0-9a-f]{64}$'");
        });

        artifact.HasKey(a => a.Id);
        artifact.Property(a => a.Id).ValueGeneratedNever();
        artifact.Property(a => a.StorageKey);
        artifact.Property(a => a.SizeBytes);
        artifact.Property(a => a.Sha256);
        artifact.Property(a => a.ContentType);
        artifact.Property(a => a.FileName);
        artifact.Property(a => a.ProducedByJobId);
        artifact.Property(a => a.CreatedAt);
        artifact.Ignore(a => a.Uri);

        // An artifact outlives the purge of the job that produced it (F029).
        artifact.HasOne<Job>()
            .WithMany()
            .HasForeignKey(a => a.ProducedByJobId)
            .HasConstraintName("fk_artifacts_jobs_produced_by_job_id")
            .OnDelete(DeleteBehavior.SetNull);
        artifact.HasIndex(a => a.ProducedByJobId).HasDatabaseName("ix_artifacts_produced_by_job_id");
    }

    private static string InList(string column, IEnumerable<string> values) =>
        $"{column} IN ({string.Join(", ", values.Select(value => $"'{value}'"))})";

    /// <summary>Distinct job types of the jobs about to be inserted, in a stable order.</summary>
    private List<string> AddedJobTypes() =>
        [.. ChangeTracker.Entries<Job>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity.Type.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    /// <summary>Sets the row version of new jobs, and increments it for every job whose row or attempts changed.</summary>
    private void UpdateRowVersions()
    {
        foreach (var entry in ChangeTracker.Entries<Job>())
        {
            var rowVersion = entry.Property<long>(RowVersion);
            if (entry.State == EntityState.Added)
            {
                rowVersion.CurrentValue = 1;
            }
            else if (entry.State == EntityState.Modified || AttemptsChanged(entry))
            {
                rowVersion.CurrentValue = rowVersion.OriginalValue + 1;
            }
        }
    }

    private bool AttemptsChanged(EntityEntry<Job> job) =>
        job.Entity.Attempts.Any(attempt => Entry(attempt).State is EntityState.Added or EntityState.Modified);
}
