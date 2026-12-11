using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api in memory. The "Testing" environment skips the migrations applied at startup
/// in development; the connection string is never opened by these tests, nor the artifact directory written.
/// </summary>
public sealed class ForgeApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Forge", "Host=localhost;Database=forge-api-tests");
        builder.UseSetting("Artifacts:RootPath", Path.Combine(Path.GetTempPath(), "forge-api-tests", "unused-artifacts"));
        TestJobTypes.Configure(builder);
        builder.ConfigureTestServices(TestBackgroundTasks.Remove);
    }
}
