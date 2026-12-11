using System.Security.Cryptography;
using Forge.Domain.Artifacts;
using Forge.Infrastructure.Artifacts;

namespace Forge.Infrastructure.Tests.Artifacts;

/// <summary><see cref="FileSystemArtifactStore"/> on a temporary directory of its own.</summary>
public sealed class FileSystemArtifactStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "forge-store-tests", Guid.NewGuid().ToString("N"));
    private readonly FileSystemArtifactStore _store;
    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    public FileSystemArtifactStoreTests() => _store = new FileSystemArtifactStore(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_content_is_stored_under_its_key_with_its_size_and_sha256()
    {
        var content = RandomNumberGenerator.GetBytes(200_000);
        var id = NewId();

        var stored = await _store.WriteAsync(id, new MemoryStream(content), maxSizeBytes: 1_000_000, _cancellationToken);

        Assert.NotNull(stored);
        Assert.Equal($"{id.Value.ToString("D")[^2..]}/{id.Value:D}", stored.StorageKey);
        Assert.Equal(content.Length, stored.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), stored.Sha256);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root, stored.StorageKey), _cancellationToken));
        Assert.Empty(TemporaryFiles());
    }

    [Fact]
    public async Task A_stored_content_reads_back_and_can_be_deleted()
    {
        var content = RandomNumberGenerator.GetBytes(1_000);
        var stored = await _store.WriteAsync(NewId(), new MemoryStream(content), 1_000, _cancellationToken);

        using (var read = new MemoryStream())
        {
            await using (var stream = _store.OpenRead(stored!.StorageKey))
            {
                await stream.CopyToAsync(read, _cancellationToken);
            }

            Assert.Equal(content, read.ToArray());
        }

        _store.Delete(stored.StorageKey);

        Assert.Empty(AllFiles());
        Assert.Throws<FileNotFoundException>(() => _store.OpenRead(stored.StorageKey));
    }

    [Fact]
    public async Task An_empty_content_is_stored()
    {
        var stored = await _store.WriteAsync(NewId(), new MemoryStream(), 10, _cancellationToken);

        Assert.Equal(0, stored!.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([])), stored.Sha256);
    }

    [Fact]
    public async Task A_content_larger_than_the_maximum_leaves_nothing()
    {
        Assert.NotNull(await _store.WriteAsync(NewId(), new MemoryStream(new byte[100]), maxSizeBytes: 100, _cancellationToken));

        var stored = await _store.WriteAsync(NewId(), new MemoryStream(new byte[101]), maxSizeBytes: 100, _cancellationToken);

        Assert.Null(stored);
        Assert.Single(AllFiles());
        Assert.Empty(TemporaryFiles());
    }

    [Fact]
    public async Task A_content_whose_source_fails_midway_leaves_nothing()
    {
        await using var source = new FailingStream(failAfterBytes: 300_000);

        await Assert.ThrowsAsync<IOException>(() => _store.WriteAsync(NewId(), source, 1_000_000, _cancellationToken));

        Assert.True(source.Position > 0);
        Assert.Empty(AllFiles());
    }

    [Fact]
    public async Task A_cancelled_write_leaves_nothing()
    {
        using var cancellation = new CancellationTokenSource();
        await using var source = new FailingStream(failAfterBytes: long.MaxValue, onRead: position =>
        {
            if (position > 200_000)
            {
                cancellation.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.WriteAsync(NewId(), source, long.MaxValue, cancellation.Token));

        Assert.Empty(AllFiles());
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..")]
    [InlineData(" ")]
    public void A_storage_key_outside_the_root_is_refused(string storageKey) =>
        Assert.ThrowsAny<ArgumentException>(() => _store.OpenRead(storageKey));

    private static ArtifactId NewId() => ArtifactId.New(DateTimeOffset.UtcNow);

    private string[] AllFiles() => Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [];

    private string[] TemporaryFiles()
    {
        var temporary = Path.Combine(_root, FileSystemArtifactStore.TemporaryDirectoryName);
        return Directory.Exists(temporary) ? Directory.GetFiles(temporary) : [];
    }

    /// <summary>Endless source of zeros that throws an <see cref="IOException"/> once it has given <c>failAfterBytes</c>.</summary>
    private sealed class FailingStream(long failAfterBytes, Action<long>? onRead = null) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= failAfterBytes)
            {
                throw new IOException("The source is gone.");
            }

            onRead?.Invoke(_position);
            var count = (int)Math.Min(buffer.Length, failAfterBytes - _position);
            buffer[..count].Clear();
            _position += count;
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
    }
}
