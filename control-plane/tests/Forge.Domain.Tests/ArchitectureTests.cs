using Forge.Tests.Shared;

namespace Forge.Domain.Tests;

public sealed class ArchitectureTests
{
    private const string Domain = "Forge.Domain";

    [Fact]
    public void Domain_does_not_reference_any_other_project() =>
        Assert.Empty(ProjectDependencies.ProjectReferences(Domain));

    [Fact]
    public void Domain_does_not_reference_any_package() =>
        Assert.Empty(ProjectDependencies.PackageReferences(Domain));

    [Fact]
    public void Domain_assembly_only_depends_on_the_base_class_library() =>
        Assert.DoesNotContain(
            ProjectDependencies.ReferencedAssemblies(Domain),
            name => !ProjectDependencies.IsBaseClassLibrary(name));
}
