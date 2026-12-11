namespace Forge.Application.JobTypes;

/// <summary>
/// An entry of the configuration section <c>JobTypes</c>, keyed by job type name, as read from the configuration:
/// <see cref="JobTypeCatalog.Create"/> checks it. Null means the value was not given.
/// </summary>
public sealed class JobTypeSettings
{
    /// <summary>Attempts of a job whose submission gives none (<c>defaultMaxAttempts</c>, required).</summary>
    public int? DefaultMaxAttempts { get; init; }

    /// <summary>Highest number of attempts a submission may ask for (<c>maxMaxAttempts</c>, required).</summary>
    public int? MaxMaxAttempts { get; init; }

    /// <summary>Timeout of a job whose submission gives none (<c>defaultTimeout</c>, e.g. <c>00:10:00</c>); none when not given.</summary>
    public TimeSpan? DefaultTimeout { get; init; }

    /// <summary>Maximum size of a payload, as UTF-8 JSON (<c>maxPayloadBytes</c>, required).</summary>
    public int? MaxPayloadBytes { get; init; }
}
