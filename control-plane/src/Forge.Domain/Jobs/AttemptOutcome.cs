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
}
