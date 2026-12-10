using Forge.Application;
using Forge.Application.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Forge.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    /// <summary>
    /// Registers the PostgreSQL persistence: <see cref="ForgeDbContext"/>, also as <see cref="IForgeDbContext"/>, and the
    /// job queue <see cref="IJobQueue"/>, scoped; the <see cref="JobNotificationListener"/> of the instance, singleton.
    /// </summary>
    public static IServiceCollection AddForgePersistence(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDbContext<ForgeDbContext>(options => ForgeDbContext.Configure(options, connectionString));
        services.AddScoped<IForgeDbContext>(provider => provider.GetRequiredService<ForgeDbContext>());
        services.AddSingleton(provider =>
            new JobNotificationListener(connectionString, provider.GetRequiredService<ILogger<JobNotificationListener>>()));
        services.AddScoped<IJobQueue, PostgresJobQueue>();
        return services;
    }

    /// <summary>Applies the pending migrations to the database.</summary>
    public static async Task MigrateForgeDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ForgeDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
