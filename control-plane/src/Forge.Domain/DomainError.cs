namespace Forge.Domain;

/// <summary>Business rule violated by a requested operation. Expected cases are returned, never thrown.</summary>
public sealed record DomainError(DomainErrorCode Code, string Message);

public enum DomainErrorCode
{
    /// <summary>The operation is not allowed in the current status of the job.</summary>
    InvalidTransition,

    /// <summary>The lease is not the current, unexpired lease of the job (fencing).</summary>
    LeaseMismatch,

    /// <summary>The current lease has not expired yet.</summary>
    LeaseNotExpired,

    /// <summary>A cancellation was confirmed although none was requested.</summary>
    CancellationNotRequested,
}
