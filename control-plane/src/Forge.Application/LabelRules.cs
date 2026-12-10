namespace Forge.Application;

/// <summary>Bounds of the labels, free key/value pairs that classify a job (F006) or a worker (F009).</summary>
public static class LabelRules
{
    public const int MaxCount = 20;

    public const int MaxKeyLength = 63;

    public const int MaxValueLength = 256;

    /// <summary>
    /// Checks labels against the bounds, adding the violations to <paramref name="errors"/> under <paramref name="field"/>.
    /// </summary>
    /// <returns>The valid labels; null when there are none (no labels and empty labels are the same).</returns>
    internal static Dictionary<string, string>? Validate(IReadOnlyDictionary<string, string?>? labels, string field, ValidationErrors errors)
    {
        if (labels is null || labels.Count == 0)
        {
            return null;
        }

        if (labels.Count > MaxCount)
        {
            errors.Add(field, $"At most {MaxCount} labels are allowed.");
        }

        var valid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in labels)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
            {
                errors.Add(field, $"The label key '{key}' must have 1 to {MaxKeyLength} characters, not only spaces.");
            }
            else if (value is null || value.Length > MaxValueLength)
            {
                errors.Add(field, $"The value of the label '{key}' must be a string of at most {MaxValueLength} characters.");
            }
            else
            {
                valid.Add(key, value);
            }
        }

        return valid;
    }
}
