namespace Forge.Domain.Jobs;

/// <summary>
/// Latest progress reported by the worker of the current or last attempt of a job (F021): a fraction between 0 and 1, a
/// free message, and the time of the heartbeat that brought it. Either the value or the message may be missing (a worker
/// may report one without the other), never both.
/// </summary>
public sealed record Progress
{
    /// <summary>Longest message kept, in characters (Unicode code points): a longer one is truncated.</summary>
    public const int MaxMessageLength = 512;

    private Progress(float? value, string? message, DateTimeOffset updatedAt)
    {
        Value = value;
        Message = message;
        UpdatedAt = updatedAt;
    }

    /// <summary>Fraction done, from 0.0 to 1.0; null when only a message was reported.</summary>
    public float? Value { get; }

    /// <summary>Free message, e.g. "50000 rows read", at most <see cref="MaxMessageLength"/> characters; null when none.</summary>
    public string? Message { get; }

    /// <summary>Time of the heartbeat that brought the latest change.</summary>
    public DateTimeOffset UpdatedAt { get; }

    /// <summary>
    /// The progress after a report of the worker, from the <paramref name="previous"/> one (null when none). A report never
    /// fails: a NaN <paramref name="value"/> is ignored, another one is brought back into [0, 1], a message longer than
    /// <see cref="MaxMessageLength"/> characters is truncated without cutting a character. A missing field (null, or NaN)
    /// leaves its previous value unchanged; a report with no field left is no change at all (<paramref name="previous"/> is
    /// returned as it is).
    /// </summary>
    public static Progress? Apply(Progress? previous, float? value, string? message, DateTimeOffset now)
    {
        Time.EnsureUtc(now, nameof(now));
        var reported = value is { } fraction && !float.IsNaN(fraction) ? Math.Clamp(fraction, 0f, 1f) : (float?)null;
        var text = message is null ? null : Truncate(message);
        if (reported is null && text is null)
        {
            return previous;
        }

        return new Progress(reported ?? previous?.Value, text ?? previous?.Message, now);
    }

    /// <summary><paramref name="message"/>, cut after <see cref="MaxMessageLength"/> code points (never inside a surrogate pair).</summary>
    private static string Truncate(string message)
    {
        // Fast path: no string of this length has more code points than UTF-16 units.
        if (message.Length <= MaxMessageLength)
        {
            return message;
        }

        var length = 0;
        var count = 0;
        foreach (var rune in message.EnumerateRunes())
        {
            if (count == MaxMessageLength)
            {
                return message[..length];
            }

            length += rune.Utf16SequenceLength;
            count++;
        }

        return message;
    }
}
