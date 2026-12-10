namespace Forge.Domain.Jobs;

/// <summary>Identity of a lease, used as the fencing token of an attempt.</summary>
public readonly record struct LeaseId
{
    public LeaseId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("A lease id cannot be empty.", nameof(value));
        }

        Value = value;
    }

    public Guid Value { get; }

    public static LeaseId New(DateTimeOffset now) => new(Guid.CreateVersion7(now));

    public override string ToString() => Value.ToString();
}
