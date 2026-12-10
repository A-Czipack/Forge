namespace Forge.Domain.Jobs;

/// <summary>Identity of a <see cref="Job"/>: a UUIDv7, sortable by creation time.</summary>
public readonly record struct JobId
{
    public JobId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("A job id cannot be empty.", nameof(value));
        }

        Value = value;
    }

    public Guid Value { get; }

    public static JobId New(DateTimeOffset now) => new(Guid.CreateVersion7(now));

    public override string ToString() => Value.ToString();
}
