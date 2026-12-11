using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Forge.Infrastructure.Tests.Persistence;

public sealed class SchemaTests(PostgresDatabase database)
{
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    /// <summary>Indexes of docs/architecture/data-model.md §2, as PostgreSQL reports them after migration.</summary>
    public static TheoryData<string, string> JobIndexes => new()
    {
        { "ix_jobs_queued", "CREATE INDEX ix_jobs_queued ON public.jobs USING btree (job_type, priority DESC, available_at) WHERE (status = 'Queued'::text)" },
        { "ix_jobs_running_lease_expires_at", "CREATE INDEX ix_jobs_running_lease_expires_at ON public.jobs USING btree (lease_expires_at) WHERE (status = 'Running'::text)" },
        { "ux_jobs_client_id_idempotency_key", "CREATE UNIQUE INDEX ux_jobs_client_id_idempotency_key ON public.jobs USING btree (client_id, idempotency_key) WHERE (idempotency_key IS NOT NULL)" },
        { "ix_jobs_created_at", "CREATE INDEX ix_jobs_created_at ON public.jobs USING btree (created_at DESC)" },
        { "ix_jobs_status_created_at", "CREATE INDEX ix_jobs_status_created_at ON public.jobs USING btree (status, created_at DESC)" },
        { "ix_jobs_retry_of_job_id", "CREATE INDEX ix_jobs_retry_of_job_id ON public.jobs USING btree (retry_of_job_id)" },
    };

    [Theory]
    [MemberData(nameof(JobIndexes))]
    public async Task The_indexes_of_the_data_model_exist_after_migration(string name, string definition)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(_cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'jobs' AND indexname = @name",
            connection);
        command.Parameters.AddWithValue("name", name);

        Assert.Equal(definition, await command.ExecuteScalarAsync(_cancellationToken));
    }

    [Fact]
    public async Task The_migrations_are_up_to_date_with_the_model()
    {
        await using var scope = database.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ForgeDbContext>();

        Assert.False(db.Database.HasPendingModelChanges(), "The model changed: add a migration (dotnet ef migrations add).");
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(_cancellationToken));
    }
}
