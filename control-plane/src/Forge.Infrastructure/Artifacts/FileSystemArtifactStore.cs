using System.Buffers;
using System.Security.Cryptography;
using Forge.Application.Artifacts;
using Forge.Domain.Artifacts;

namespace Forge.Infrastructure.Artifacts;

/// <summary>
/// <see cref="IArtifactStore"/> on a directory of the local file system (ADR-0009, MVP). A content is
/// written to <c>{root}/.tmp/</c>, then renamed to <c>{root}/{xx}/{id}</c> once complete (atomic on one volume):
/// a content is either absent or whole. <c>xx</c>, the last two hexadecimal digits of the id, spreads the files
/// over 256 directories.
/// </summary>
public sealed class FileSystemArtifactStore : IArtifactStore
{
    /// <summary>Directory of the contents being written, under the root.</summary>
    public const string TemporaryDirectoryName = ".tmp";

    private const int BufferSize = 81_920;

    private readonly string _root;
    private readonly string _temporary;

    public FileSystemArtifactStore(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _root = Path.GetFullPath(rootPath);
        _temporary = Path.Combine(_root, TemporaryDirectoryName);
    }

    public async Task<StoredContent?> WriteAsync(ArtifactId id, Stream content, long maxSizeBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSizeBytes);

        var key = StorageKeyOf(id);
        var final = PathOf(key);
        Directory.CreateDirectory(_temporary);
        var temporary = Path.Combine(_temporary, $"{id}.tmp");
        var moved = false;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken)) > 0)
                {
                    size += read;
                    if (size > maxSizeBytes)
                    {
                        return null;
                    }

                    sha256.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                // Durable before it becomes visible: an artifact is never read back truncated.
                file.Flush(flushToDisk: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            File.Move(temporary, final, overwrite: false);
            moved = true;
            return new StoredContent(key, size, Convert.ToHexStringLower(sha256.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!moved)
            {
                File.Delete(temporary);
            }
        }
    }

    public Stream OpenRead(string storageKey) =>
        new FileStream(PathOf(storageKey), FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public void Delete(string storageKey) => File.Delete(PathOf(storageKey));

    /// <summary>Key of the content of an artifact: <c>{xx}/{id}</c>, relative to the root, with '/' separators.</summary>
    internal static string StorageKeyOf(ArtifactId id)
    {
        var name = id.Value.ToString("D");
        return $"{name[^2..]}/{name}";
    }

    private string PathOf(string storageKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        var path = Path.GetFullPath(Path.Combine(_root, storageKey));
        return path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : throw new ArgumentException("The storage key must designate a file under the root.", nameof(storageKey));
    }
}
