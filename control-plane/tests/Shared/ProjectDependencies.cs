using System.Reflection;
using System.Xml.Linq;

namespace Forge.Tests.Shared;

/// <summary>
/// Reads the declared (csproj) and compiled (assembly metadata) dependencies of a
/// Control Plane project, to write architecture tests on the layering rules.
/// </summary>
internal static class ProjectDependencies
{
    private const string SolutionFileName = "Forge.sln";

    /// <summary>Names of the projects referenced by <c>src/{projectName}/{projectName}.csproj</c>.</summary>
    public static IReadOnlyList<string> ProjectReferences(string projectName) =>
        ReferenceIncludes(projectName, "ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Ids of the NuGet packages referenced by <c>src/{projectName}/{projectName}.csproj</c>.</summary>
    public static IReadOnlyList<string> PackageReferences(string projectName) =>
        ReferenceIncludes(projectName, "PackageReference")
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Names of the assemblies the compiled project assembly references.</summary>
    public static IReadOnlyList<string> ReferencedAssemblies(string projectName) =>
        Assembly.Load(new AssemblyName(projectName))
            .GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>True for assemblies of the .NET base class library.</summary>
    public static bool IsBaseClassLibrary(string assemblyName) =>
        assemblyName is "System" or "netstandard" or "mscorlib"
        || assemblyName.StartsWith("System.", StringComparison.Ordinal);

    private static IEnumerable<string> ReferenceIncludes(string projectName, string itemType)
    {
        var project = XDocument.Load(ProjectFilePath(projectName));
        return project.Descendants()
            .Where(element => element.Name.LocalName == itemType)
            .Select(element => (string?)element.Attribute("Include") ?? string.Empty);
    }

    private static string ProjectFilePath(string projectName)
    {
        var path = Path.Combine(SolutionDirectory(), "src", projectName, $"{projectName}.csproj");
        return File.Exists(path) ? path : throw new FileNotFoundException("Project file not found.", path);
    }

    private static string SolutionDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName)))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"{SolutionFileName} not found above {AppContext.BaseDirectory}.");
    }
}
