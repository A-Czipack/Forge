namespace Forge.Domain.Jobs;

/// <summary>Error of a failed attempt: a stable machine-readable code and a human-readable message.</summary>
public sealed record ExecutionError
{
    public ExecutionError(string code, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(message);
        Code = code;
        Message = message;
    }

    /// <summary>Error recorded when a lease expires before the worker reports an outcome.</summary>
    public static ExecutionError LeaseExpired { get; } =
        new("LeaseExpired", "The lease expired before the worker reported an outcome.");

    public string Code { get; }

    public string Message { get; }
}
