namespace Forge.Domain.Jobs;

/// <summary>
/// Identity of a <see cref="Job"/>: a UUIDv7, sortable by creation time. Ids are ordered as their
/// UUIDs (the order of their text form, which is also PostgreSQL's order of <c>uuid</c>).
/// </summary>
public readonly record struct JobId : IComparable<JobId>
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

    public static bool operator <(JobId left, JobId right) => left.Value < right.Value;

    public static bool operator >(JobId left, JobId right) => left.Value > right.Value;

    public static bool operator <=(JobId left, JobId right) => left.Value <= right.Value;

    public static bool operator >=(JobId left, JobId right) => left.Value >= right.Value;

    public int CompareTo(JobId other) => Value.CompareTo(other.Value);

    public override string ToString() => Value.ToString();
}
