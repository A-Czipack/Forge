using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Forge.Infrastructure.Persistence;

/// <summary>
/// Used by "dotnet ef" only (adding or scripting migrations needs no database). The connection
/// string comes from <c>ConnectionStrings__Forge</c>, else the local docker-compose database.
/// </summary>
public sealed class ForgeDesignTimeDbContextFactory : IDesignTimeDbContextFactory<ForgeDbContext>
{
    private const string LocalConnectionString = "Host=localhost;Port=5432;Database=forge;Username=forge";

    public ForgeDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Forge") is { Length: > 0 } configured
            ? configured
            : LocalConnectionString;
        var options = new DbContextOptionsBuilder<ForgeDbContext>();
        ForgeDbContext.Configure(options, connectionString);
        return new ForgeDbContext(options.Options);
    }
}
