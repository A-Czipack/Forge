using Npgsql;

namespace Forge.Api.Tests;

/// <summary>
/// An empty database of its own on the PostgreSQL server of <see cref="ForgeApiDatabaseFactory"/>, for the tests whose
/// operation spans every job or worker of the database (the reaper, the liveness tracker); dropped on dispose.
/// </summary>
internal sealed class IsolatedDatabase : IAsyncDisposable
{
    private readonly string _serverConnectionString;

    private IsolatedDatabase(string serverConnectionString, string name)
    {
        _serverConnectionString = serverConnectionString;
        Name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = name }.ConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    /// <summary>Creates an empty database (no schema) on the server of the shared database.</summary>
    public static async Task<IsolatedDatabase> CreateAsync(ForgeApiDatabaseFactory shared)
    {
        var database = new IsolatedDatabase(shared.ConnectionString, $"forge_isolated_{Guid.NewGuid():N}");
        await database.ExecuteOnServerAsync($"CREATE DATABASE \"{database.Name}\"");
        return database;
    }

    /// <summary>Makes the database refuse every connection, and ends the open ones: PostgreSQL is unavailable to it.</summary>
    public async Task MakeUnavailableAsync()
    {
        await ExecuteOnServerAsync($"ALTER DATABASE \"{Name}\" WITH ALLOW_CONNECTIONS false");
        await ExecuteOnServerAsync($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{Name}'");
    }

    /// <summary>Accepts connections again after <see cref="MakeUnavailableAsync"/>.</summary>
    public Task MakeAvailableAsync() => ExecuteOnServerAsync($"ALTER DATABASE \"{Name}\" WITH ALLOW_CONNECTIONS true");

    /// <summary>Closes the pooled connections to the database, broken ones included (after <see cref="MakeUnavailableAsync"/>).</summary>
    public void ClearPool()
    {
        using var connection = new NpgsqlConnection(ConnectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    public async ValueTask DisposeAsync()
    {
        ClearPool();
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)");
    }

    private async Task ExecuteOnServerAsync(string sql)
    {
        // The statements above take no parameters; the database name is generated here.
        await using var connection = new NpgsqlConnection(_serverConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
