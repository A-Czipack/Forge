namespace Forge.Domain;

internal static class Time
{
    /// <summary>Guards that a timestamp is in UTC, as every timestamp of the domain.</summary>
    public static DateTimeOffset EnsureUtc(DateTimeOffset value, string paramName) =>
        value.Offset == TimeSpan.Zero
            ? value
            : throw new ArgumentException("Timestamps must be in UTC.", paramName);
}
