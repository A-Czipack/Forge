using Forge.Domain.Jobs;

namespace Forge.Domain.Tests.Jobs;

public sealed class JobTypeTests
{
    [Theory]
    [InlineData("csv.transform")]
    [InlineData("csv.transform.v2")]
    [InlineData("csv.transform.v10")]
    [InlineData("sql.query")]
    [InlineData("my_domain.export_v2")]
    [InlineData("s3.put2")]
    public void Accepts_lower_case_domain_action_and_optional_version(string value)
    {
        Assert.True(JobType.TryParse(value, out var jobType));
        Assert.Equal(value, jobType.Value);
        Assert.Equal(value, jobType.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("csv")]
    [InlineData("CSV.transform")]
    [InlineData("csv.Transform")]
    [InlineData("csv.transform.V2")]
    [InlineData("csv.transform.v0")]
    [InlineData("csv.transform.v")]
    [InlineData("csv.transform.x2")]
    [InlineData("csv.transform.v2.extra")]
    [InlineData(".transform")]
    [InlineData("csv.")]
    [InlineData("1csv.transform")]
    [InlineData("csv._transform")]
    [InlineData("csv-x.transform")]
    [InlineData("csv transform")]
    [InlineData(" csv.transform")]
    [InlineData("csv.transform\n")]
    public void Rejects_other_formats(string? value)
    {
        Assert.False(JobType.TryParse(value, out var jobType));
        Assert.Null(jobType);
    }

    [Fact]
    public void Rejects_names_longer_than_the_maximum()
    {
        var name = "a." + new string('b', JobType.MaxLength - 2);
        Assert.True(JobType.TryParse(name, out _));
        Assert.False(JobType.TryParse(name + "b", out _));
    }

    [Fact]
    public void Parse_throws_on_invalid_format() =>
        Assert.Throws<FormatException>(() => JobType.Parse("Not a type"));

    [Fact]
    public void Is_compared_by_value() =>
        Assert.Equal(JobType.Parse("csv.transform"), JobType.Parse("csv.transform"));
}
