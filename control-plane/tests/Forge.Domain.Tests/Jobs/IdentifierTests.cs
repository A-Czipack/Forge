using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

public sealed class IdentifierTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Job_ids_are_uuid_v7_carrying_their_creation_time()
    {
        var id = JobId.New(_now);

        Assert.Equal(7, id.Value.Version);
        Assert.Equal(_now.ToUnixTimeMilliseconds(), UnixMillisecondsOf(id.Value));
    }

    [Fact]
    public void Lease_ids_are_unique_uuid_v7()
    {
        var first = LeaseId.New(_now);
        var second = LeaseId.New(_now);

        Assert.Equal(7, first.Value.Version);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Identifiers_cannot_be_empty()
    {
        Assert.Throws<ArgumentException>(() => new JobId(Guid.Empty));
        Assert.Throws<ArgumentException>(() => new LeaseId(Guid.Empty));
    }

    [Fact]
    public void Identifiers_are_compared_by_value()
    {
        var value = Guid.CreateVersion7(_now);

        Assert.Equal(new JobId(value), new JobId(value));
        Assert.Equal(new LeaseId(value), new LeaseId(value));
    }

    [Fact]
    public void Job_ids_are_ordered_as_their_uuid_text()
    {
        var earlier = new JobId(Guid.Parse("0193a1b2-0000-7000-8000-000000000001"));
        var later = new JobId(Guid.Parse("f193a1b2-0000-7000-8000-000000000000"));

        Assert.True(earlier < later);
        Assert.True(later > earlier);
        var same = new JobId(earlier.Value);
        Assert.True(earlier <= same && earlier >= same && earlier <= later && later >= earlier);
        Assert.True(earlier.CompareTo(later) < 0);
        Assert.True(JobId.New(_now) < JobId.New(_now.AddMilliseconds(1)));
    }

    [Fact]
    public void A_lease_id_reads_back_from_its_text_form_in_any_case()
    {
        var leaseId = LeaseId.New(_now);

        Assert.True(LeaseId.TryParse(leaseId.ToString(), out var parsed));
        Assert.Equal(leaseId, parsed);
        Assert.True(LeaseId.TryParse(leaseId.ToString().ToUpperInvariant(), out parsed));
        Assert.Equal(leaseId, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("lease-1")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("0193b4d2a6e07c3e9f1a2b3c4d5e6f70")]
    [InlineData("{0193b4d2-a6e0-7c3e-9f1a-2b3c4d5e6f70}")]
    public void Any_other_text_is_not_a_lease_id(string? text)
    {
        Assert.False(LeaseId.TryParse(text, out var leaseId));
        Assert.Equal(default, leaseId);
    }

    private static long UnixMillisecondsOf(Guid uuidV7)
    {
        // The first 48 bits of a UUIDv7 (big-endian) are the Unix timestamp in milliseconds.
        var bytes = uuidV7.ToByteArray(bigEndian: true);
        long milliseconds = 0;
        for (var i = 0; i < 6; i++)
        {
            milliseconds = (milliseconds << 8) | bytes[i];
        }

        return milliseconds;
    }
}
