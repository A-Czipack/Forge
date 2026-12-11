using Forge.Api.BackgroundTasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Forge.Api.Tests;

/// <summary>
/// The background tasks of Forge.Api (<see cref="LeaseReaper"/>, <see cref="WorkerLivenessTracker"/>, F016) work on every
/// job and worker of their database: the test hosts on the shared database run without them, so that one test's clock does
/// not expire the leases or put offline the workers of another. Their tests run them on a database of their own.
/// </summary>
internal static class TestBackgroundTasks
{
    /// <summary>Removes the background tasks registered by Program.cs; fails if they are not all registered.</summary>
    public static void Remove(IServiceCollection services)
    {
        var tasks = services
            .Where(service => service.ServiceType == typeof(IHostedService)
                && service.ImplementationType?.IsAssignableTo(typeof(PeriodicBackgroundTask)) == true)
            .ToList();
        Assert.Equal(
            [typeof(LeaseReaper), typeof(WorkerLivenessTracker)],
            tasks.Select(task => task.ImplementationType).OrderBy(type => type!.Name, StringComparer.Ordinal));
        foreach (var task in tasks)
        {
            services.Remove(task);
        }
    }
}
