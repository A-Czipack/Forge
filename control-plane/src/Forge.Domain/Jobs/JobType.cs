using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Forge.Domain.Jobs;

/// <summary>
/// Stable name of the requested processing, formatted <c>domain.action[.vN]</c> in lower case
/// (for example <c>csv.transform</c> or <c>csv.transform.v2</c>).
/// </summary>
public sealed partial record JobType
{
    /// <summary>Maximum length of a job type name.</summary>
    public const int MaxLength = 64;

    private JobType(string value) => Value = value;

    public string Value { get; }

    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out JobType? jobType)
    {
        jobType = value is { Length: > 0 and <= MaxLength } && Format().IsMatch(value) ? new JobType(value) : null;
        return jobType is not null;
    }

    public static JobType Parse(string value) =>
        TryParse(value, out var jobType)
            ? jobType
            : throw new FormatException($"'{value}' is not a valid job type: expected 'domain.action[.vN]' in lower case.");

    public override string ToString() => Value;

    [GeneratedRegex(@"^[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*(\.v[1-9][0-9]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Format();
}
