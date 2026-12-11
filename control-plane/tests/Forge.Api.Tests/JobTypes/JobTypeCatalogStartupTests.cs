namespace Forge.Api.Tests.JobTypes;

/// <summary>The Control Plane does not start on an inconsistent job type catalogue (F014).</summary>
public sealed class JobTypeCatalogStartupTests
{
    [Theory]
    [InlineData("JobTypes:Bad.Type:maxPayloadBytes", "100")]
    [InlineData("JobTypes:csv.transform:maxPayloadBytes", "1048577")]
    [InlineData("JobTypes:csv.transform:defaultMaxAttempts", "11")]
    [InlineData("JobTypes:csv.transform:defaultTimeout", "1.00:00:01")]
    public void An_inconsistent_catalogue_entry_prevents_the_startup(string key, string value)
    {
        using var factory = new ForgeApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        var exception = Assert.Throws<InvalidOperationException>(() => configured.Services);

        Assert.Contains("job type catalogue", exception.Message, StringComparison.Ordinal);
    }
}
