using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

/// <summary>Normalization of a reported progress (F021).</summary>
public sealed class ProgressTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_report_without_any_field_is_no_change()
    {
        var previous = Progress.Apply(null, 0.5f, "half", _now);

        Assert.Null(Progress.Apply(null, null, null, _now));
        Assert.Null(Progress.Apply(null, float.NaN, null, _now));
        Assert.Same(previous, Progress.Apply(previous, null, null, _now.AddSeconds(10)));
        Assert.Same(previous, Progress.Apply(previous, float.NaN, null, _now.AddSeconds(10)));
    }

    [Fact]
    public void A_message_of_the_maximum_length_is_kept_whole()
    {
        var message = new string('é', Progress.MaxMessageLength);

        Assert.Equal(message, Progress.Apply(null, null, message, _now)!.Message);
    }

    [Fact]
    public void A_message_is_truncated_after_512_code_points_without_cutting_a_surrogate_pair()
    {
        // "😀" is one code point, two UTF-16 units: 600 of them are 1 200 units.
        var message = string.Concat(Enumerable.Repeat("😀", 600));

        var truncated = Progress.Apply(null, null, message, _now)!.Message!;

        Assert.Equal(Progress.MaxMessageLength, truncated.EnumerateRunes().Count());
        Assert.Equal(2 * Progress.MaxMessageLength, truncated.Length);
        Assert.False(char.IsHighSurrogate(truncated[^1]));
    }

    [Fact]
    public void An_empty_message_is_a_message()
    {
        var progress = Progress.Apply(Progress.Apply(null, 0.5f, "half", _now), null, string.Empty, _now.AddSeconds(10));

        Assert.Equal(string.Empty, progress!.Message);
        Assert.Equal(0.5f, progress.Value);
    }

    [Fact]
    public void The_time_must_be_utc()
    {
        Assert.Throws<ArgumentException>(() => Progress.Apply(null, 0.5f, null, new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.FromHours(1))));
    }
}
