using Forge.Tests.Shared;

namespace Forge.Infrastructure.Tests;

public sealed class ArchitectureTests
{
    private const string Infrastructure = "Forge.Infrastructure";

    [Fact]
    public void Infrastructure_only_references_application_and_domain() =>
        Assert.Equal(["Forge.Application", "Forge.Domain"], ProjectDependencies.ProjectReferences(Infrastructure));

    [Fact]
    public void Infrastructure_assembly_does_not_depend_on_the_api() =>
        Assert.DoesNotContain("Forge.Api", ProjectDependencies.ReferencedAssemblies(Infrastructure));
}
