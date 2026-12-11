using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Artifacts;

public sealed class ArtifactTests
{
    private const string Sha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static readonly DateTimeOffset _now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_artifact_keeps_its_metadata_and_is_referenced_by_its_uri()
    {
        var id = ArtifactId.New(_now);

        var artifact = Artifact.Create(id, "ab/key", 42, Sha256, "text/csv", "orders.csv", null, _now);

        Assert.Equal(id, artifact.Id);
        Assert.Equal($"artifact://{id.Value:D}", artifact.Uri);
        Assert.Equal("ab/key", artifact.StorageKey);
        Assert.Equal(42, artifact.SizeBytes);
        Assert.Equal(Sha256, artifact.Sha256);
        Assert.Equal("text/csv", artifact.ContentType);
        Assert.Equal("orders.csv", artifact.FileName);
        Assert.Equal(_now, artifact.CreatedAt);
    }

    [Fact]
    public void An_artifact_may_be_empty_and_have_no_file_name()
    {
        var artifact = Artifact.Create(ArtifactId.New(_now), "ab/key", 0, Sha256, "application/octet-stream", fileName: null, producedByJobId: null, _now);

        Assert.Equal(0, artifact.SizeBytes);
        Assert.Null(artifact.FileName);
        Assert.Null(artifact.ProducedByJobId);
    }

    [Fact]
    public void An_artifact_keeps_the_job_that_produced_it()
    {
        var jobId = JobId.New(_now);

        var artifact = Artifact.Create(ArtifactId.New(_now), "ab/key", 1, Sha256, "text/csv", "output.csv", jobId, _now);

        Assert.Equal(jobId, artifact.ProducedByJobId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b85")]
    [InlineData("g3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    public void The_sha256_must_be_64_lowercase_hexadecimal_digits(string sha256) =>
        Assert.Throws<ArgumentException>(() => Artifact.Create(ArtifactId.New(_now), "ab/key", 1, sha256, "text/csv", null, null, _now));

    [Fact]
    public void The_other_metadata_are_guarded()
    {
        var id = ArtifactId.New(_now);

        Assert.Throws<ArgumentException>(() => Artifact.Create(id, " ", 1, Sha256, "text/csv", null, null, _now));
        Assert.Throws<ArgumentOutOfRangeException>(() => Artifact.Create(id, "ab/key", -1, Sha256, "text/csv", null, null, _now));
        Assert.Throws<ArgumentException>(() => Artifact.Create(id, "ab/key", 1, Sha256, "", null, null, _now));
        Assert.Throws<ArgumentException>(() => Artifact.Create(id, "ab/key", 1, Sha256, "text/csv", " ", null, _now));
        Assert.Throws<ArgumentException>(() => Artifact.Create(id, "ab/key", 1, Sha256, "text/csv", null, null, _now.ToOffset(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Artifact_ids_are_unique_uuid_v7_and_never_empty()
    {
        var first = ArtifactId.New(_now);

        Assert.Equal(7, first.Value.Version);
        Assert.NotEqual(first, ArtifactId.New(_now));
        Assert.Equal(first, new ArtifactId(first.Value));
        Assert.Throws<ArgumentException>(() => new ArtifactId(Guid.Empty));
    }
}
