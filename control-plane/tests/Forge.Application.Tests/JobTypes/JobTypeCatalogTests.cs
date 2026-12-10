using Forge.Application.JobTypes;
using Forge.Domain.Jobs;

namespace Forge.Application.Tests.JobTypes;

public sealed class JobTypeCatalogTests
{
    private static JobTypeSettings Valid(int defaultMaxAttempts = 3, int maxMaxAttempts = 10, TimeSpan? defaultTimeout = null, int maxPayloadBytes = 65_536) =>
        new()
        {
            DefaultMaxAttempts = defaultMaxAttempts,
            MaxMaxAttempts = maxMaxAttempts,
            DefaultTimeout = defaultTimeout,
            MaxPayloadBytes = maxPayloadBytes,
        };

    [Fact]
    public void Configured_types_are_defined_and_listed_by_name()
    {
        var catalog = JobTypeCatalog.Create(new Dictionary<string, JobTypeSettings?>
        {
            ["sql.query"] = Valid(defaultMaxAttempts: 1, maxMaxAttempts: 1, maxPayloadBytes: 1),
            ["csv.transform"] = Valid(defaultTimeout: TimeSpan.FromMinutes(10), maxPayloadBytes: JobTypeCatalog.PayloadBytesCeiling),
        });

        Assert.Equal(["csv.transform", "sql.query"], catalog.Types.Select(type => type.Type.Value));
        Assert.True(catalog.TryGet(JobType.Parse("csv.transform"), out var csv));
        Assert.Equal(new JobTypeDefinition(JobType.Parse("csv.transform"), 3, 10, TimeSpan.FromMinutes(10), 1024 * 1024), csv);
        Assert.True(catalog.Contains(JobType.Parse("sql.query")));
        Assert.False(catalog.Contains(JobType.Parse("foo.bar")));
        Assert.False(catalog.TryGet(JobType.Parse("csv.transform.v2"), out _));
    }

    [Fact]
    public void An_empty_catalogue_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => JobTypeCatalog.Create(null));
        Assert.Throws<InvalidOperationException>(() => JobTypeCatalog.Create(new Dictionary<string, JobTypeSettings?>()));
    }

    public static TheoryData<string, JobTypeSettings?> InconsistentEntries => new()
    {
        { "CSV.Transform", Valid() },
        { "csv", Valid() },
        { "csv.transform", null },
        { "csv.transform", new JobTypeSettings { MaxMaxAttempts = 10, MaxPayloadBytes = 100 } },
        { "csv.transform", new JobTypeSettings { DefaultMaxAttempts = 3, MaxPayloadBytes = 100 } },
        { "csv.transform", new JobTypeSettings { DefaultMaxAttempts = 3, MaxMaxAttempts = 10 } },
        { "csv.transform", Valid(defaultMaxAttempts: 0) },
        { "csv.transform", Valid(defaultMaxAttempts: 11) },
        { "csv.transform", Valid(defaultMaxAttempts: 1, maxMaxAttempts: 0) },
        { "csv.transform", Valid(defaultTimeout: TimeSpan.Zero) },
        { "csv.transform", Valid(defaultTimeout: TimeSpan.FromSeconds(-1)) },
        { "csv.transform", Valid(defaultTimeout: TimeSpan.FromMilliseconds(1500)) },
        { "csv.transform", Valid(defaultTimeout: TimeSpan.FromSeconds(86_401)) },
        { "csv.transform", Valid(maxPayloadBytes: 0) },
        { "csv.transform", Valid(maxPayloadBytes: JobTypeCatalog.PayloadBytesCeiling + 1) },
    };

    [Theory]
    [MemberData(nameof(InconsistentEntries))]
    public void An_inconsistent_entry_is_refused(string name, JobTypeSettings? entry)
    {
        var settings = new Dictionary<string, JobTypeSettings?> { ["sql.query"] = Valid(), [name] = entry };

        var exception = Assert.Throws<InvalidOperationException>(() => JobTypeCatalog.Create(settings));

        Assert.StartsWith("The job type catalogue is invalid:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var settings = new Dictionary<string, JobTypeSettings?>
        {
            ["Bad"] = Valid(),
            ["csv.transform"] = Valid(maxPayloadBytes: 0),
        };

        var exception = Assert.Throws<InvalidOperationException>(() => JobTypeCatalog.Create(settings));

        Assert.Contains("'Bad' is not a job type", exception.Message, StringComparison.Ordinal);
        Assert.Contains("JobTypes:csv.transform:maxPayloadBytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_bounds_of_24_hours_and_1_second_are_accepted()
    {
        var catalog = JobTypeCatalog.Create(new Dictionary<string, JobTypeSettings?>
        {
            ["a.day"] = Valid(defaultTimeout: TimeSpan.FromHours(24)),
            ["a.second"] = Valid(defaultTimeout: TimeSpan.FromSeconds(1)),
        });

        Assert.Equal([TimeSpan.FromHours(24), TimeSpan.FromSeconds(1)], catalog.Types.Select(type => type.DefaultTimeout));
    }
}
