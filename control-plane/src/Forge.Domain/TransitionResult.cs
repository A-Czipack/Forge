namespace Forge.Domain;

/// <summary>
/// Outcome of a state transition: applied, accepted as an idempotent replay (no effect),
/// or rejected with a <see cref="DomainError"/>.
/// </summary>
public sealed class TransitionResult
{
    private TransitionResult(DomainError? error, bool isReplay)
    {
        Error = error;
        IsReplay = isReplay;
    }

    /// <summary>The transition was applied.</summary>
    public static TransitionResult Applied { get; } = new(null, isReplay: false);

    /// <summary>The same transition had already been applied: accepted, without effect.</summary>
    public static TransitionResult Replayed { get; } = new(null, isReplay: true);

    public DomainError? Error { get; }

    public bool IsReplay { get; }

    public bool IsSuccess => Error is null;

    public static TransitionResult Rejected(DomainErrorCode code, string message) => new(new DomainError(code, message), isReplay: false);
}
