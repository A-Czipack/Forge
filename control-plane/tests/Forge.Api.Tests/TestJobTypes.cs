using Microsoft.AspNetCore.Hosting;

namespace Forge.Api.Tests;

/// <summary>
/// Job types added to the catalogue of the test hosts, beside <c>csv.transform</c> from appsettings.json (F014):
/// a submission must use a type of the catalogue.
/// </summary>
internal static class TestJobTypes
{
    /// <summary>No default timeout, payload up to the 1 MiB ceiling.</summary>
    public const string Large = "api_tests.large";

    /// <summary>Small bounds: 2 attempts by default, 4 at most, 90 s timeout by default, payload of 100 bytes at most.</summary>
    public const string Bounded = "api_tests.bounded";

    /// <summary>Another type, for the tests that need two.</summary>
    public const string Other = "api_tests.other";

    /// <summary>Submitted only by the test of the NOTIFY sent on submission.</summary>
    public const string Notified = "api_tests.notified";

    /// <summary>Submitted only by the test of the long poll woken by a submission.</summary>
    public const string LeaseWakeUp = "api_tests.lease_wake_up";

    /// <summary>Declared only by the workers of the test of <c>GET /api/v1/job-types</c>.</summary>
    public const string Listed = "api_tests.listed";

    /// <summary>Leased only by the worker of the test of a manual retry run to success (F018).</summary>
    public const string Retried = "api_tests.retried";

    /// <summary>Every type above, configured like <see cref="Large"/> unless said otherwise.</summary>
    public static readonly string[] All = [Large, Bounded, Other, Notified, LeaseWakeUp, Listed, Retried];

    public static void Configure(IWebHostBuilder builder)
    {
        foreach (var type in All)
        {
            builder.UseSetting($"JobTypes:{type}:defaultMaxAttempts", "3");
            builder.UseSetting($"JobTypes:{type}:maxMaxAttempts", "10");
            builder.UseSetting($"JobTypes:{type}:maxPayloadBytes", (1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        builder.UseSetting($"JobTypes:{Bounded}:defaultMaxAttempts", "2");
        builder.UseSetting($"JobTypes:{Bounded}:maxMaxAttempts", "4");
        builder.UseSetting($"JobTypes:{Bounded}:defaultTimeout", "00:01:30");
        builder.UseSetting($"JobTypes:{Bounded}:maxPayloadBytes", "100");
    }
}
