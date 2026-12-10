namespace Forge.Domain.Jobs;

/// <summary>Kind of failure reported by a worker for an attempt.</summary>
public enum FailureKind
{
    /// <summary>Transient failure: the job is queued again if attempts remain.</summary>
    Retryable,

    /// <summary>Definitive failure (for example an invalid payload): the job fails without retry.</summary>
    Fatal,

    /// <summary>The worker confirms the cancellation requested for the job.</summary>
    Cancelled,
}
