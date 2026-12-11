using Forge.Application;

namespace Forge.Infrastructure;

/// <summary>The shared, thread-safe pseudo-random generator of .NET (<see cref="Random.Shared"/>).</summary>
public sealed class SystemRandom : IRandom
{
    public double NextDouble() => Random.Shared.NextDouble();
}
