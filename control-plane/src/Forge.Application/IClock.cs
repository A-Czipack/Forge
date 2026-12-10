namespace Forge.Application;

/// <summary>
/// Source of the current time, injected so that time-dependent code is testable.
/// Implementations must return UTC (offset zero).
/// </summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
