using Forge.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    /// <summary>Registers the PostgreSQL persistence: <see cref="ForgeDbContext"/>, also as <see cref="IForgeDbContext"/>, scoped.</summary>
    public static IServiceCollection AddForgePersistence(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDbContext<ForgeDbContext>(options => ForgeDbContext.Configure(options, connectionString));
        services.AddScoped<IForgeDbContext>(provider => provider.GetRequiredService<ForgeDbContext>());
        return services;
    }

    /// <summary>Applies the pending migrations to the database.</summary>
    public static async Task MigrateForgeDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ForgeDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
