namespace Forge.Domain.Jobs;

/// <summary>Outcome of an <see cref="Attempt"/>.</summary>
public enum AttemptOutcome
{
    Running,
    Succeeded,
    Retryable,
    Fatal,
    Cancelled,
    LeaseExpired,

    /// <summary>The attempt reached its deadline (start + timeout of the job) before the worker reported an outcome (F020).</summary>
    Timeout,
}
