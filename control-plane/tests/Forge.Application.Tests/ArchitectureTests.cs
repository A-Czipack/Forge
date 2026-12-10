using Forge.Tests.Shared;

namespace Forge.Application.Tests;

public sealed class ArchitectureTests
{
    private const string Application = "Forge.Application";

    [Fact]
    public void Application_only_references_the_domain() =>
        Assert.Equal(["Forge.Domain"], ProjectDependencies.ProjectReferences(Application));

    /// <summary>EF Core abstractions only, never a database provider (ADR-0014).</summary>
    [Fact]
    public void Application_only_references_the_ef_core_package() =>
        Assert.Equal(["Microsoft.EntityFrameworkCore"], ProjectDependencies.PackageReferences(Application));

    [Theory]
    [InlineData("Forge.Infrastructure")]
    [InlineData("Forge.Api")]
    public void Application_assembly_does_not_depend_on_outer_layers(string outerLayer) =>
        Assert.DoesNotContain(outerLayer, ProjectDependencies.ReferencedAssemblies(Application));
}
