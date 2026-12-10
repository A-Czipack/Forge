using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Forge.Api.Tests;

/// <summary>
/// Hosts Forge.Api in memory. The "Testing" environment skips the migrations applied at startup
/// in development; the connection string is never opened by these tests.
/// </summary>
public sealed class ForgeApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Forge", "Host=localhost;Database=forge-api-tests");
    }
}
