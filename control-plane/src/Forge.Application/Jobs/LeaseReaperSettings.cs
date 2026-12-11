namespace Forge.Application.Jobs;

/// <summary>Timing and batch size of the lease reaper (F016), from the configuration section <c>LeaseReaper</c>.</summary>
public sealed class LeaseReaperSettings
{
    /// <summary>Configuration section of the settings.</summary>
    public const string Section = "LeaseReaper";

    /// <summary>Default <see cref="Interval"/>: 5 seconds.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    /// <summary>Default <see cref="BatchSize"/>: 100 jobs.</summary>
    public const int DefaultBatchSize = 100;

    /// <summary>Time between two passes of the reaper (<c>LeaseReaper:Interval</c>).</summary>
    public TimeSpan Interval { get; init; } = DefaultInterval;

    /// <summary>Most jobs whose lease is expired in one transaction (<c>LeaseReaper:BatchSize</c>), at least 1.</summary>
    public int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>Every inconsistency of the settings: interval not positive, batch size below 1.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Interval <= TimeSpan.Zero)
        {
            problems.Add($"{Section}:Interval must be positive.");
        }

        if (BatchSize < 1)
        {
            problems.Add($"{Section}:BatchSize must be at least 1.");
        }

        return problems;
    }
}
