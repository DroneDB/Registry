using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;

namespace Registry.Web.Test.Support;

/// <summary>The services that read the live picture of the jobs, built by hand over a job storage and a job index.</summary>
public static class JobsSnapshotScenarios
{
    /// <summary>The recurring jobs as <paramref name="monitor"/> has them, with default schedules unless given.</summary>
    public static RecurringJobsReader Recurring(IJobsMonitor monitor, JobScheduleOptions? schedule = null) =>
        new(monitor, Microsoft.Extensions.Options.Options.Create(schedule ?? new JobScheduleOptions()), Microsoft.Extensions.Options.Options.Create(new UpdateCheckOptions()));

    /// <summary>
    /// Reads pictures as the application does, with inputs of its own, refreshed before each one. The usual run times are
    /// read first, so the first picture has them.
    /// </summary>
    /// <param name="monitor">The job storage.</param>
    /// <param name="query">The job index the picture reads.</param>
    /// <param name="jobIndex">
    /// Registers the job index the usual run times are read from, in scopes of their own, with the options of its context
    /// for the job hosts.
    /// </param>
    /// <param name="time">The clock.</param>
    /// <param name="folder">The storage folders, or null for none.</param>
    public static Func<Task<JobsSnapshotDto>> Reader(IJobsMonitor monitor, IJobIndexQuery query,
        Action<IServiceCollection> jobIndex, TimeProvider time, string? folder = null)
    {
        var services = new ServiceCollection();
        jobIndex(services);
        var heartbeats = new JobHostHeartbeats(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), time);
        var metrics = JobMetricsScenarios.Service(jobIndex, time);
        var inputs = new JobHealthInputs(monitor, Recurring(monitor),
            Microsoft.Extensions.Options.Options.Create(new StorageOptions { DatasetsPath = folder }),
            metrics, heartbeats, time, NullLogger<JobHealthInputs>.Instance);

        var service = new JobsSnapshotService(monitor, query, inputs,
            Microsoft.Extensions.Options.Options.Create(new JobsConsoleSettings()), time);

        return async () =>
        {
            await metrics.RunP95Async();
            await inputs.RefreshAsync();
            return await service.BuildAsync();
        };
    }
}
