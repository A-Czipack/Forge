namespace Forge.Application;

/// <summary>Source of random numbers, injected so that the code drawing them is testable (e.g. the jitter of a retry delay).</summary>
public interface IRandom
{
    /// <summary>A number drawn uniformly in [0, 1[.</summary>
    double NextDouble();
}
