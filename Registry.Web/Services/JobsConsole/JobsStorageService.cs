using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Hosting;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// How full the job storage and the task history are: their tables with the ids left, the jobs of each state, how long
/// they are kept and the jobs that clean them up. The two databases may be on different servers, of different kinds.
/// </summary>
public sealed class JobsStorageService(JobStorage storage, IConfiguration configuration, IJobsMonitor monitor,
    RecurringJobsReader recurring, RegistryContext context, IOptions<JobScheduleOptions> schedule,
    IOptions<JobsConsoleSettings> settings)
{
    internal string TablesPrefix { get; init; } = RegistryJobsServiceCollectionExtensions.MySqlTablesPrefix;

    public JobStorageDto Get()
    {
        // Only the MySQL job storage has tables to run out of
        var jobStorage = HangfireMySql.ConnectionString(storage, configuration);
        var taskDays = schedule.Value.JobIndexRetentionDays > 0
            ? schedule.Value.JobIndexRetentionDays
            : JobScheduleOptions.DefaultJobIndexRetentionDays;
        var cleanups = RecurringJobIds.All.Where(job => job.Cleanup).Select(job => job.Id).ToHashSet();

        return new JobStorageDto(jobStorage != null,
            jobStorage == null ? [] : [.. MySqlTables.Read(jobStorage, TablesPrefix).Concat(TaskTable()).Select(Table)],
            monitor.StateCounts().OrderBy(count => count.Key, StringComparer.Ordinal)
                .Select(count => new JobStateCountDto(count.Key, count.Value))
                .ToList(),
            // The InMemory storage does not use the setting
            new JobStorageRetentionDto(
                jobStorage != null && monitor.Retention().Succeeded is { } kept ? (int)kept.TotalDays : null,
                taskDays),
            recurring.Read().Where(job => cleanups.Contains(job.Id)).ToList());
    }

    // The table of the task history, when the registry database is a MySQL one too
    private IEnumerable<MySqlTableFacts> TaskTable()
    {
        if (!context.Database.IsMySql())
            return [];

        var name = context.Model.FindEntityType(typeof(JobIndex))!.GetTableName()!;
        return MySqlTables.Read(context.Database.GetConnectionString()!, name)
            .Where(table => string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private JobTableDto Table(MySqlTableFacts table)
    {
        double? used = table is { NextId: { } next, MaxId: { } max } ? (double)next / max : null;
        return new JobTableDto(table.Name, table.Rows, table.DataBytes, table.IndexBytes, table.NextId, table.MaxId,
            used, used is { } share ? JobHealthRules.IdLevel(share, settings.Value.Health)?.Level : null);
    }
}
