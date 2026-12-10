using Forge.Application.Artifacts;
using Microsoft.Extensions.DependencyInjection;

namespace Forge.Infrastructure.Artifacts;

public static class ArtifactStorageExtensions
{
    /// <summary>Registers the <see cref="FileSystemArtifactStore"/> rooted at <paramref name="rootPath"/>, as <see cref="IArtifactStore"/>.</summary>
    public static IServiceCollection AddForgeFileSystemArtifactStore(this IServiceCollection services, string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        services.AddSingleton<IArtifactStore>(new FileSystemArtifactStore(rootPath));
        return services;
    }
}
