using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities;

/// <summary>DI registration of the jobs console.</summary>
public static class JobsConsoleServiceCollectionExtensions
{
    /// <summary>
    /// The read side of the job store, for every host that has one: the console and the live job servers both use it.
    /// </summary>
    public static IServiceCollection AddJobsMonitor(this IServiceCollection services)
    {
        services.TryAddSingleton<IJobsMonitor, HangfireJobsMonitor>();
        return services;
    }

    /// <summary>The row each host that runs job servers writes about itself, for the console to read.</summary>
    public static IServiceCollection AddJobHostHeartbeat(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<JobHostHeartbeats>();
        services.TryAddSingleton<HostResourceReader>();
        services.AddHostedService<JobHostHeartbeatService>();
        return services;
    }

    /// <summary>The console itself. Web host only.</summary>
    public static IServiceCollection AddJobsConsole(this IServiceCollection services)
    {
        services.AddJobsMonitor();
        services.AddSingleton<SystemJobScan>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<JobHostHeartbeats>();
        services.AddSingleton<JobMetricsService>();
        services.AddScoped<TaskListFilterParser>();

        // The live picture: read while someone watches it, shared by every viewer
        services.AddSingleton<RecurringJobsReader>();
        services.AddSingleton<JobHealthInputs>();
        services.AddScoped<JobsSnapshotService>();
        services.AddSingleton<JobsSnapshotPublisher>();

        // What a console reads besides it
        services.AddScoped<JobQueuesService>();
        services.AddSingleton<JobNodeProbes>();
        services.AddScoped<JobServersService>();
        services.AddScoped<SystemJobsService>();
        services.AddScoped<JobDetailService>();
        services.AddScoped<FailureGroupsService>();
        services.AddScoped<JobsStorageService>();

        // What a console does
        services.AddScoped<JobActionsService>();
        services.AddScoped<JobActionExecutor>();
        services.AddScoped<RecurringJobTrigger>();
        return services;
    }
}
