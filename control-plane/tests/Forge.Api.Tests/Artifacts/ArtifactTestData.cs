using Forge.Infrastructure.Artifacts;
using Forge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Api.Tests.Artifacts;

/// <summary>
/// Collection of the artifact tests: they run one at a time, so that what is stored (files, rows) can be
/// compared before and after a test.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ArtifactTestGroup
{
    public const string Name = "Artifacts";
}

/// <summary>
/// Collection of the tests that measure the memory of the test process: run alone, after every other test, so that
/// the allocations of concurrent tests are not counted. Alone, it also keeps the store unchanged during each test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MemoryTestGroup
{
    public const string Name = "Memory";
}

/// <summary>What the artifact store and the <c>artifacts</c> table hold, to check that a failed upload leaves nothing.</summary>
internal sealed record StoredArtifacts(int Rows, string[] Files, string[] TemporaryFiles)
{
    public static async Task<StoredArtifacts> ReadAsync(ForgeApiDatabaseFactory factory, CancellationToken cancellationToken)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<ForgeDbContext>().Artifacts.CountAsync(cancellationToken);
        var root = factory.ArtifactsRoot;
        var temporary = Path.Combine(root, FileSystemArtifactStore.TemporaryDirectoryName);
        var files = Directory.Exists(root)
            ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => !path.StartsWith(temporary, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];
        var temporaryFiles = Directory.Exists(temporary) ? Directory.GetFiles(temporary) : [];
        return new StoredArtifacts(rows, files, temporaryFiles);
    }

    /// <summary>Waits until the uploads in progress are finished (no temporary file), for at most ten seconds.</summary>
    public static async Task<StoredArtifacts> ReadSettledAsync(ForgeApiDatabaseFactory factory, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var stored = await ReadAsync(factory, cancellationToken);
            if (stored.TemporaryFiles.Length == 0 || DateTime.UtcNow > deadline)
            {
                return stored;
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    public void AssertSameAs(StoredArtifacts before)
    {
        Assert.Empty(TemporaryFiles);
        Assert.Equal(before.Rows, Rows);
        Assert.Equal(before.Files, Files);
    }
}
