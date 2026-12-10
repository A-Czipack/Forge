namespace Forge.Application.Artifacts;

/// <summary>Limits of the artifacts, from the configuration section <c>Artifacts</c>.</summary>
public sealed class ArtifactLimits
{
    /// <summary>Default <see cref="MaxSizeBytes"/>: 1 GiB.</summary>
    public const long DefaultMaxSizeBytes = 1L << 30;

    /// <summary>Maximum size of an artifact content (<c>Artifacts:MaxSizeBytes</c>).</summary>
    public long MaxSizeBytes { get; init; } = DefaultMaxSizeBytes;
}
