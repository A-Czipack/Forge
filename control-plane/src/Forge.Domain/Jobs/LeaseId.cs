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

    /// <summary>
    /// Reads a lease id in its text form (<see cref="ToString"/>: 32 hexadecimal digits in groups separated by
    /// hyphens, of any case). False for any other text, and for the empty UUID.
    /// </summary>
    public static bool TryParse(string? text, out LeaseId leaseId)
    {
        if (Guid.TryParseExact(text, "D", out var value) && value != Guid.Empty)
        {
            leaseId = new LeaseId(value);
            return true;
        }

        leaseId = default;
        return false;
    }

    public override string ToString() => Value.ToString();
}
