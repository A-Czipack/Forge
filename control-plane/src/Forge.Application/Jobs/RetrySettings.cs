using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// Backoff between the attempts of a job (F017), from the configuration section <c>Retry</c>: the same for every job type.
/// </summary>
public sealed class RetrySettings
{
    /// <summary>Configuration section of the settings.</summary>
    public const string Section = "Retry";

    /// <summary>Default <see cref="BaseDelay"/>: 5 seconds.</summary>
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(5);

    /// <summary>Default <see cref="MaxDelay"/>: 5 minutes.</summary>
    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>Default <see cref="Jitter"/>: 20 %.</summary>
    public const double DefaultJitter = 0.2;

    /// <summary>Delay after the first attempt, before jitter (<c>Retry:BaseDelay</c>).</summary>
    public TimeSpan BaseDelay { get; init; } = DefaultBaseDelay;

    /// <summary>Cap of the delay before jitter (<c>Retry:MaxDelay</c>); not shorter than <see cref="BaseDelay"/>.</summary>
    public TimeSpan MaxDelay { get; init; } = DefaultMaxDelay;

    /// <summary>Largest relative deviation of a delay (<c>Retry:Jitter</c>), at least 0 and less than 1.</summary>
    public double Jitter { get; init; } = DefaultJitter;

    /// <summary>Every inconsistency of the settings: delays not positive, a cap shorter than the base, a jitter out of [0, 1[.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (BaseDelay <= TimeSpan.Zero)
        {
            problems.Add($"{Section}:BaseDelay must be positive.");
        }

        if (MaxDelay <= TimeSpan.Zero)
        {
            problems.Add($"{Section}:MaxDelay must be positive.");
        }
        else if (MaxDelay < BaseDelay)
        {
            problems.Add($"{Section}:MaxDelay must not be shorter than {Section}:BaseDelay.");
        }

        if (!(Jitter is >= 0 and < 1))
        {
            problems.Add($"{Section}:Jitter must be at least 0 and less than 1.");
        }

        return problems;
    }

    /// <summary>The policy of the domain; the settings must be consistent (no <see cref="Problems"/>).</summary>
    public RetryPolicy ToPolicy() => new(BaseDelay, MaxDelay, Jitter);
}
