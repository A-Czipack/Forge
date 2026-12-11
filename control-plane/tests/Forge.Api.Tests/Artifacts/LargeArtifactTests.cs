using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Forge.Api.Tests.Artifacts;

/// <summary>
/// Acceptance criteria of F008 on a real Kestrel server: a 500 MB artifact goes up and down streamed with at most
/// 100 MB of additional memory, and an upload cut by the client leaves nothing. The memory measured is the managed heap
/// of the test process, which hosts the Control Plane and its client: the tests run alone (<see cref="MemoryTestGroup"/>).
/// </summary>
[Collection(MemoryTestGroup.Name)]
public sealed class LargeArtifactTests(ForgeApiDatabaseFactory database)
{
    private const long Size = 500L * 1000 * 1000;
    private const long MaxAdditionalMemory = 100L * 1000 * 1000;

    private static readonly Uri _artifacts = new("/api/v1/artifacts", UriKind.Relative);

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_500_MB_artifact_is_uploaded_then_downloaded_with_less_than_100_MB_of_additional_memory()
    {
        await using var factory = new KestrelForgeApiFactory(database);
        using var client = factory.CreateSocketClient();
        await using var source = new GeneratedContent(Size);
        using var memory = new PeakMemory();

        string sha256;
        Uri location;
        using (var upload = await client.PostAsync(_artifacts, new StreamContent(source), _cancellationToken))
        {
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            var body = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(_cancellationToken)).RootElement;
            Assert.Equal(Size, body.GetProperty("sizeBytes").GetInt64());
            sha256 = body.GetProperty("sha256").GetString()!;
            location = upload.Headers.Location!;
        }

        Assert.Equal(source.Sha256, sha256);
        var afterUpload = memory.PeakAdditionalBytes;

        using (var download = await client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, _cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(Size, download.Content.Headers.ContentLength);
            Assert.Equal($"\"{sha256}\"", download.Headers.ETag?.Tag);
            var (length, downloadedSha256) = await HashAsync(await download.Content.ReadAsStreamAsync(_cancellationToken));
            Assert.Equal(Size, length);
            Assert.Equal(sha256, downloadedSha256);
        }

        var peak = memory.PeakAdditionalBytes;
        Assert.True(afterUpload < MaxAdditionalMemory, $"The upload took {afterUpload / 1_000_000} MB of additional memory.");
        Assert.True(peak < MaxAdditionalMemory, $"The download took {peak / 1_000_000} MB of additional memory.");
    }

    [Fact]
    public async Task An_upload_cut_by_the_client_leaves_neither_a_visible_artifact_nor_a_final_file()
    {
        await using var factory = new KestrelForgeApiFactory(database);
        using var client = factory.CreateSocketClient();
        var before = await StoredArtifacts.ReadAsync(database, _cancellationToken);
        await using var source = new GeneratedContent(length: 50_000_000, failAfterBytes: 20_000_000);

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.PostAsync(_artifacts, new StreamContent(source), _cancellationToken));

        Assert.Equal(20_000_000, source.Position);
        (await StoredArtifacts.ReadSettledAsync(database, _cancellationToken)).AssertSameAs(before);
    }

    private async Task<(long Length, string Sha256)> HashAsync(Stream content)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(81_920);
        try
        {
            long length = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, _cancellationToken)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                length += read;
            }

            return (length, Convert.ToHexStringLower(sha256.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Samples the managed heap every few milliseconds and keeps its peak above the heap at creation.</summary>
    private sealed class PeakMemory : IDisposable
    {
        private readonly long _baseline;
        private readonly Thread _sampler;
        private volatile bool _stopped;
        private long _peak;

        public PeakMemory()
        {
            _baseline = GC.GetTotalMemory(forceFullCollection: true);
            _peak = _baseline;
            _sampler = new Thread(Sample) { IsBackground = true, Name = "peak-memory" };
            _sampler.Start();
        }

        public long PeakAdditionalBytes => Interlocked.Read(ref _peak) - _baseline;

        public void Dispose()
        {
            _stopped = true;
            _sampler.Join();
        }

        private void Sample()
        {
            while (!_stopped)
            {
                var current = GC.GetTotalMemory(forceFullCollection: false);
                if (current > Interlocked.Read(ref _peak))
                {
                    Interlocked.Exchange(ref _peak, current);
                }

                Thread.Sleep(5);
            }
        }
    }
}
