using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Builds;

/// <summary>Registration of the build scheduling every job host shares.</summary>
public static class BuildSchedulingServiceCollectionExtensions
{
    /// <summary>
    /// libddb's build manifest by role, the one place that queues builds, the pending flag it sets and the
    /// pending-build retry it starts (both <see cref="BuildPendingService"/>), the builds of the entries an index write
    /// changed besides its own (<see cref="ChangedEntryBuilds"/>); builds queued without an
    /// origin run as the service (the web host replaces the requester with the signed-in user). Needs the job
    /// services (<see cref="IBackgroundJobsProcessor"/>, <see cref="BuildPendingService"/>).
    /// </summary>
    public static IServiceCollection AddBuildScheduling(this IServiceCollection services)
    {
        services.AddSingleton<IBuildArtifactResolver, BuildArtifactResolver>();
        services.AddScoped<BuildScheduler>();
        // Stateless: its own instance, as the pending-build ports have theirs
        services.AddScoped<IUnbuiltBuildQueue, BuildScheduler>();
        services.AddScoped<ChangedEntryBuilds>();
        services.AddScoped<IPendingBuildFlag, BuildPendingService>();
        services.AddScoped<IPendingBuildRetry, BuildPendingService>();
        services.AddScoped<IBuildRequester, ServiceBuildRequester>();
        return services;
    }
}
