using System.Globalization;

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

    /// <summary>Error recorded when an attempt reaches its deadline before the worker reports an outcome (F020).</summary>
    public static ExecutionError Timeout(TimeSpan timeout) =>
        new("Timeout", string.Create(CultureInfo.InvariantCulture, $"The attempt exceeded its timeout of {timeout.TotalSeconds:0.###} s."));

    public string Code { get; }

    public string Message { get; }
}
