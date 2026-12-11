namespace Forge.Domain.Jobs;

/// <summary>
/// Exponential backoff between the attempts of a job (F017, docs/architecture/job-lifecycle.md §2): after the failure of
/// attempt <c>n</c>, the job waits <c>min(BaseDelay × 2^(n−1), MaxDelay) × (1 + u)</c>, with <c>u</c> uniform in
/// [−<see cref="Jitter"/>, +<see cref="Jitter"/>]. The jitter applies after the cap, so that the jobs failed by the same
/// outage do not come back together. The random draw is given by the caller: the policy itself is deterministic.
/// </summary>
public sealed record RetryPolicy
{
    // Past this exponent, BaseDelay × 2^exponent exceeds any MaxDelay (BaseDelay ≥ 1 tick, MaxDelay < 2^63 ticks):
    // bounding it first keeps the computation finite whatever the attempt number.
    private const int MaxExponent = 63;

    /// <param name="baseDelay">Delay after the first attempt, before jitter; positive.</param>
    /// <param name="maxDelay">Cap of the delay before jitter; not shorter than <paramref name="baseDelay"/>.</param>
    /// <param name="jitter">Largest relative deviation of the delay, at least 0 and less than 1.</param>
    public RetryPolicy(TimeSpan baseDelay, TimeSpan maxDelay, double jitter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(baseDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay, baseDelay);
        if (!(jitter is >= 0 and < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(jitter), jitter, "The jitter must be at least 0 and less than 1.");
        }

        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
        Jitter = jitter;
    }

    public TimeSpan BaseDelay { get; }

    public TimeSpan MaxDelay { get; }

    public double Jitter { get; }

    /// <summary>Delay before the next attempt once attempt <paramref name="attempt"/> has failed, in whole milliseconds.</summary>
    /// <param name="attempt">Number of the failed attempt, from 1.</param>
    /// <param name="draw">
    /// Uniform random draw in [0, 1] (e.g. <see cref="Random.NextDouble"/>): 0 gives the shortest delay, 0.5 the delay
    /// without jitter, 1 the longest.
    /// </param>
    public TimeSpan DelayAfter(int attempt, double draw)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        if (!(draw is >= 0 and <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(draw), draw, "The draw must be between 0 and 1.");
        }

        var exponent = Math.Min(attempt - 1, MaxExponent);
        var capped = Math.Min(BaseDelay.TotalMilliseconds * Math.Pow(2, exponent), MaxDelay.TotalMilliseconds);
        var deviation = Jitter * ((2 * draw) - 1);
        var milliseconds = Math.Round(capped * (1 + deviation));
        return milliseconds >= TimeSpan.MaxValue.TotalMilliseconds ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(milliseconds);
    }
}
