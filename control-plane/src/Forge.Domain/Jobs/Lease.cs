namespace Forge.Domain.Jobs;

/// <summary>Exclusive, temporary right of a worker to run the current attempt of a job.</summary>
public sealed record Lease(LeaseId Id, string WorkerId, DateTimeOffset ExpiresAt)
{
    /// <summary>A lease is valid strictly before its expiry time.</summary>
    public bool IsExpiredAt(DateTimeOffset now) => now >= ExpiresAt;
}
