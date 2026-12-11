using System.Globalization;
using Forge.Application.Jobs;
using Forge.Application.Workers;

namespace Forge.Api;

/// <summary>
/// Reads the timing of the workers (section <c>Workers</c>) and of the lease reaper (section <c>LeaseReaper</c>). A missing
/// value takes its default. Throws, listing every invalid value, when one is malformed or the settings are inconsistent.
/// </summary>
internal static class TimingSettings
{
    public static (WorkerSettings Workers, LeaseReaperSettings LeaseReaper) Read(IConfiguration configuration)
    {
        var problems = new List<string>();
        var workers = new WorkerSettings
        {
            LeaseDuration = ReadDuration(configuration, "Workers:LeaseDuration", WorkerSettings.DefaultLeaseDuration, problems),
            HeartbeatInterval = ReadDuration(configuration, "Workers:HeartbeatInterval", WorkerSettings.DefaultHeartbeatInterval, problems),
            OfflineAfter = ReadDuration(configuration, "Workers:OfflineAfter", WorkerSettings.DefaultOfflineAfter, problems),
        };
        var leaseReaper = new LeaseReaperSettings
        {
            Interval = ReadDuration(configuration, $"{LeaseReaperSettings.Section}:Interval", LeaseReaperSettings.DefaultInterval, problems),
            BatchSize = ReadInteger(configuration, $"{LeaseReaperSettings.Section}:BatchSize", LeaseReaperSettings.DefaultBatchSize, problems),
        };

        problems.AddRange(workers.Problems());
        problems.AddRange(leaseReaper.Problems());
        return problems.Count == 0
            ? (workers, leaseReaper)
            : throw new InvalidOperationException($"The timing settings are invalid: {string.Join(" ", problems)}");
    }

    private static TimeSpan ReadDuration(IConfiguration configuration, string key, TimeSpan defaultValue, List<string> problems)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return defaultValue;
        }

        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        problems.Add($"{key} must be a duration (hh:mm:ss), not '{text}'.");
        return defaultValue;
    }

    private static int ReadInteger(IConfiguration configuration, string key, int defaultValue, List<string> problems)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return defaultValue;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        problems.Add($"{key} must be an integer, not '{text}'.");
        return defaultValue;
    }
}
