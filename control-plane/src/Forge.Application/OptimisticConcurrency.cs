using Microsoft.EntityFrameworkCore;

namespace Forge.Application;

/// <summary>
/// Retries a use case whose save conflicts with a concurrent change of the same job (optimistic concurrency on
/// <c>row_version</c>, see <see cref="IForgeDbContext.Jobs"/>): for example a heartbeat and the completion of one of
/// its jobs. Each try reads again from a cleared change tracker, so the operation must read everything it changes.
/// </summary>
internal static class OptimisticConcurrency
{
    /// <summary>Tries of an operation before its conflict is let through.</summary>
    public const int MaxTries = 5;

    public static async Task<T> RetryAsync<T>(IForgeDbContext db, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (tries < MaxTries)
            {
                db.ChangeTracker.Clear();
            }
        }
    }
}
