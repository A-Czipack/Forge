namespace Forge.Domain.Artifacts;

/// <summary>Identity of an <see cref="Artifact"/>: a UUIDv7, sortable by creation time.</summary>
public readonly record struct ArtifactId
{
    public ArtifactId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("An artifact id cannot be empty.", nameof(value));
        }

        Value = value;
    }

    public Guid Value { get; }

    public static ArtifactId New(DateTimeOffset now) => new(Guid.CreateVersion7(now));

    public override string ToString() => Value.ToString();
}
