using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <param name="State">The Hangfire state of the jobs.</param>
/// <param name="Type">Only the jobs of this type, or every type.</param>
/// <param name="Queue">Only the jobs of this queue, or every queue.</param>
public sealed record SystemJobFilter(string State, SystemJobType? Type = null, string? Queue = null);

public sealed record SystemJob(MonitoredJob Job, SystemJobDescription Description);

/// <param name="Next">Where the next read continues, or null when no job is left.</param>
/// <param name="Scanned">How many jobs of the state this read looked at.</param>
public sealed record SystemJobPage(IReadOnlyList<SystemJob> Items, int? Next, int Scanned);

/// <summary>
/// The system jobs of a state: those that are no task, by their type and by having no task row. The job store lists the
/// jobs of a state with no filter, so one read looks at a bounded number of them and says where to continue.
/// </summary>
public sealed class SystemJobScan(IJobsMonitor monitor)
{
    /// <summary>The most jobs one read returns.</summary>
    public const int PageSize = 50;

    /// <param name="filter">The state, and what to keep of it.</param>
    /// <param name="from">How many jobs of the state to skip, the newest first.</param>
    /// <param name="withTask">Those of the given job ids that have a task row.</param>
    public async Task<SystemJobPage> ReadAsync(SystemJobFilter filter, int from,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>> withTask,
        CancellationToken cancellationToken)
    {
        var jobs = monitor.JobsInState(filter.State, from, IJobsMonitor.MaxJobsPerRead);
        var others = jobs.Where(job => !IndexedJobTypes.Includes(job.Job)).ToList();
        IReadOnlySet<string> tasks = others.Count == 0
            ? new HashSet<string>()
            : await withTask(others.Select(job => job.Id).ToList(), cancellationToken);

        var items = others.Where(job => !tasks.Contains(job.Id))
            .Select(job => new SystemJob(job, SystemJobs.Describe(job)))
            .Where(job => (filter.Type == null || job.Description.Type == filter.Type) &&
                          (filter.Queue == null || job.Job.Queue == filter.Queue))
            .Take(PageSize)
            .ToList();

        // A full page stops at its last job: what follows it in this read is for the next one
        var scanned = items.Count == PageSize
            ? jobs.TakeWhile(job => job.Id != items[^1].Job.Id).Count() + 1
            : jobs.Count;
        var more = scanned < jobs.Count || jobs.Count == IJobsMonitor.MaxJobsPerRead;

        return new SystemJobPage(items, more ? Math.Max(0, from) + scanned : null, scanned);
    }
}
