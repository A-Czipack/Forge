using System.Security.Cryptography;

namespace Forge.Api.Tests.Artifacts;

/// <summary>
/// Content of a given length generated while it is read, never held in memory, whose SHA-256 is computed on the way.
/// With <c>failAfterBytes</c>, the read fails there, as an upload cut by the client.
/// </summary>
internal sealed class GeneratedContent(long length, long failAfterBytes = long.MaxValue) : Stream
{
    private static readonly byte[] _block = RandomNumberGenerator.GetBytes(64 * 1024 + 7);

    private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _position;
    private string? _sha256Hex;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position { get => _position; set => throw new NotSupportedException(); }

    /// <summary>SHA-256 of the whole content, in lowercase hexadecimal, once it has been read to its end (even if disposed since).</summary>
    public string Sha256 => _sha256Hex ?? throw new InvalidOperationException("The content was not read to its end.");

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= failAfterBytes)
        {
            throw new IOException("The client is gone.");
        }

        var count = (int)Math.Min(Math.Min(buffer.Length, length - _position), failAfterBytes - _position);
        var filled = 0;
        while (filled < count)
        {
            var offset = (int)((_position + filled) % _block.Length);
            var chunk = Math.Min(count - filled, _block.Length - offset);
            _block.AsSpan(offset, chunk).CopyTo(buffer[filled..]);
            filled += chunk;
        }

        _sha256.AppendData(buffer[..count]);
        _position += count;
        if (_position == length && _sha256Hex is null)
        {
            _sha256Hex = Convert.ToHexStringLower(_sha256.GetCurrentHash());
        }

        return count;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count)));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sha256.Dispose();
        }

        base.Dispose(disposing);
    }
}
