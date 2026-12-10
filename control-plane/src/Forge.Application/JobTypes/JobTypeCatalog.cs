using System.Diagnostics.CodeAnalysis;
using Forge.Domain.Jobs;

namespace Forge.Application.JobTypes;

/// <summary>A job type of the catalogue and its parameters (F014).</summary>
/// <param name="Type">Name of the job type.</param>
/// <param name="DefaultMaxAttempts">Attempts of a job whose submission gives none.</param>
/// <param name="MaxMaxAttempts">Highest number of attempts a submission may ask for.</param>
/// <param name="DefaultTimeout">Timeout of a job whose submission gives none; null for none.</param>
/// <param name="MaxPayloadBytes">Maximum size of a payload, as UTF-8 JSON.</param>
public sealed record JobTypeDefinition(
    JobType Type,
    int DefaultMaxAttempts,
    int MaxMaxAttempts,
    TimeSpan? DefaultTimeout,
    int MaxPayloadBytes);

/// <summary>
/// The job types the Control Plane accepts (ADR-0011, F014), from the configuration section <c>JobTypes</c>.
/// A submission of a type missing from it is refused; a worker declaring such a type is told so at registration.
/// </summary>
public sealed class JobTypeCatalog
{
    /// <summary>Configuration section of the catalogue.</summary>
    public const string Section = "JobTypes";

    /// <summary>Fewest attempts of a job.</summary>
    public const int MinMaxAttempts = 1;

    /// <summary>Bounds of the timeout of a job, whatever its type: one second to 24 hours.</summary>
    public const int MinTimeoutSeconds = 1;

    /// <inheritdoc cref="MinTimeoutSeconds"/>
    public const int MaxTimeoutSeconds = 86_400;

    /// <summary>Ceiling of <see cref="JobTypeDefinition.MaxPayloadBytes"/>: 1 MiB. Larger data goes through an artifact.</summary>
    public const int PayloadBytesCeiling = 1024 * 1024;

    private readonly Dictionary<JobType, JobTypeDefinition> _types;

    private JobTypeCatalog(IEnumerable<JobTypeDefinition> types)
    {
        _types = types.ToDictionary(type => type.Type);
        Types = [.. _types.Values.OrderBy(type => type.Type.Value, StringComparer.Ordinal)];
    }

    /// <summary>Every job type of the catalogue, by name in ordinal order.</summary>
    public IReadOnlyList<JobTypeDefinition> Types { get; }

    public bool TryGet(JobType type, [NotNullWhen(true)] out JobTypeDefinition? definition) =>
        _types.TryGetValue(type, out definition);

    public bool Contains(JobType type) => _types.ContainsKey(type);

    /// <summary>
    /// The catalogue of the configured job types. Throws, listing every problem, when it is empty or an entry is
    /// inconsistent: name not a job type, value missing or out of bounds, default above the maximum.
    /// </summary>
    public static JobTypeCatalog Create(IReadOnlyDictionary<string, JobTypeSettings?>? settings)
    {
        if (settings is null || settings.Count == 0)
        {
            throw new InvalidOperationException($"The job type catalogue is empty: declare at least one job type in the section '{Section}'.");
        }

        var problems = new List<string>();
        var definitions = new List<JobTypeDefinition>();
        foreach (var (name, entry) in settings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (Define(name, entry ?? new JobTypeSettings(), problems) is { } definition)
            {
                definitions.Add(definition);
            }
        }

        return problems.Count == 0
            ? new JobTypeCatalog(definitions)
            : throw new InvalidOperationException($"The job type catalogue is invalid: {string.Join(" ", problems)}");
    }

    private static JobTypeDefinition? Define(string name, JobTypeSettings entry, List<string> problems)
    {
        var count = problems.Count;
        var prefix = $"{Section}:{name}:";
        if (!JobType.TryParse(name, out var type))
        {
            problems.Add($"'{name}' is not a job type: expected 'domain.action[.vN]' in lower case, in at most {JobType.MaxLength} characters.");
        }

        if (entry.MaxMaxAttempts is not { } maxMaxAttempts)
        {
            problems.Add($"{prefix}maxMaxAttempts is required.");
        }
        else if (maxMaxAttempts < MinMaxAttempts)
        {
            problems.Add($"{prefix}maxMaxAttempts must be at least {MinMaxAttempts}.");
        }

        if (entry.DefaultMaxAttempts is not { } defaultMaxAttempts)
        {
            problems.Add($"{prefix}defaultMaxAttempts is required.");
        }
        else if (defaultMaxAttempts < MinMaxAttempts || defaultMaxAttempts > entry.MaxMaxAttempts)
        {
            problems.Add($"{prefix}defaultMaxAttempts must be between {MinMaxAttempts} and maxMaxAttempts.");
        }

        if (entry.DefaultTimeout is { } timeout
            && (timeout.Ticks % TimeSpan.TicksPerSecond != 0
                || timeout < TimeSpan.FromSeconds(MinTimeoutSeconds)
                || timeout > TimeSpan.FromSeconds(MaxTimeoutSeconds)))
        {
            problems.Add($"{prefix}defaultTimeout must be a whole number of seconds between {MinTimeoutSeconds} and {MaxTimeoutSeconds}.");
        }

        if (entry.MaxPayloadBytes is not { } maxPayloadBytes)
        {
            problems.Add($"{prefix}maxPayloadBytes is required.");
        }
        else if (maxPayloadBytes is < 1 or > PayloadBytesCeiling)
        {
            problems.Add($"{prefix}maxPayloadBytes must be between 1 and {PayloadBytesCeiling}.");
        }

        return problems.Count == count
            ? new JobTypeDefinition(type!, entry.DefaultMaxAttempts!.Value, entry.MaxMaxAttempts!.Value, entry.DefaultTimeout, entry.MaxPayloadBytes!.Value)
            : null;
    }
}
