using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// Position in a list of jobs sorted by <see cref="Job.CreatedAt"/> then <see cref="Job.Id"/>, both
/// descending: the last job of a page. The next page holds the jobs strictly after it in that order.
/// </summary>
/// <remarks>
/// Its text form is opaque to clients: base64url of the creation time (UTC ticks, big-endian) followed
/// by the id (16 bytes, big-endian). It is not signed: it only says where to resume, the filters and
/// (from F023) the client restriction of the request still apply.
/// </remarks>
public sealed record JobCursor(DateTimeOffset CreatedAt, JobId Id)
{
    private const int TicksBytes = sizeof(long);
    private const int IdBytes = 16;
    private const int Bytes = TicksBytes + IdBytes;

    public static JobCursor After(JobSummary job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(job.CreatedAt, job.Id);
    }

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out JobCursor? cursor)
    {
        cursor = null;
        if (text is null || !Base64Url.IsValid(text, out var length) || length != Bytes)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[Bytes];
        if (Base64Url.DecodeFromChars(text, bytes) != Bytes)
        {
            return false;
        }

        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes[..TicksBytes]);
        var id = new Guid(bytes[TicksBytes..], bigEndian: true);
        if (ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks || id == Guid.Empty)
        {
            return false;
        }

        cursor = new JobCursor(new DateTimeOffset(ticks, TimeSpan.Zero), new JobId(id));
        return true;
    }

    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[Bytes];
        BinaryPrimitives.WriteInt64BigEndian(bytes[..TicksBytes], CreatedAt.UtcTicks);
        if (!Id.Value.TryWriteBytes(bytes[TicksBytes..], bigEndian: true, out _))
        {
            throw new InvalidOperationException("A job id takes 16 bytes.");
        }

        return Base64Url.EncodeToString(bytes);
    }
}
