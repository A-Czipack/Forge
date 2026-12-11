using System.Globalization;
using Forge.Application.Jobs;
using Forge.Application.Workers;

namespace Forge.Api;

/// <summary>
/// Reads the timing of the workers (section <c>Workers</c>), of the lease reaper (section <c>LeaseReaper</c>) and of the
/// retries (section <c>Retry</c>). A missing value takes its default. Throws, listing every invalid value, when one is malformed or the settings are inconsistent.
/// </summary>
internal static class TimingSettings
{
    public static (WorkerSettings Workers, LeaseReaperSettings LeaseReaper, RetrySettings Retry) Read(IConfiguration configuration)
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
        var retry = new RetrySettings
        {
            BaseDelay = ReadDuration(configuration, $"{RetrySettings.Section}:BaseDelay", RetrySettings.DefaultBaseDelay, problems),
            MaxDelay = ReadDuration(configuration, $"{RetrySettings.Section}:MaxDelay", RetrySettings.DefaultMaxDelay, problems),
            Jitter = ReadNumber(configuration, $"{RetrySettings.Section}:Jitter", RetrySettings.DefaultJitter, problems),
        };

        problems.AddRange(workers.Problems());
        problems.AddRange(leaseReaper.Problems());
        problems.AddRange(retry.Problems());
        return problems.Count == 0
            ? (workers, leaseReaper, retry)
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

    private static double ReadNumber(IConfiguration configuration, string key, double defaultValue, List<string> problems)
    {
        var text = configuration[key];
        if (string.IsNullOrWhiteSpace(text))
        {
            return defaultValue;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
        {
            return value;
        }

        problems.Add($"{key} must be a number, not '{text}'.");
        return defaultValue;
    }
}
