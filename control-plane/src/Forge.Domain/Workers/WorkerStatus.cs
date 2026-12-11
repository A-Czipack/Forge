namespace Forge.Domain.Workers;

/// <summary>Status of a worker, from its registration, its deregistration or its heartbeats. Informational: the leases decide who executes a job.</summary>
public enum WorkerStatus
{
    /// <summary>Registered and taking jobs.</summary>
    Online,

    /// <summary>Finishing its jobs before stopping, without taking new ones (F022).</summary>
    Draining,

    /// <summary>Deregistered, or without heartbeat for too long.</summary>
    Offline,
}
