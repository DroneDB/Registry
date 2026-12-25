using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// Reads one live picture of the jobs: the job storage first, then the job index, a few indexed reads one after the
/// other. Its cost does not depend on the history: it reads the running and the waiting tasks and the ends of the last
/// hour. The recurring jobs and the job hosts are read again in some of the pictures only
/// (<see cref="JobHealthInputs.CurrentAsync"/>).
/// </summary>
public sealed class JobsSnapshotService(IJobsMonitor monitor, IJobIndexQuery query, JobHealthInputs inputs,
    IOptions<JobsConsoleSettings> settings, TimeProvider time)
{
    /// <summary>The most running jobs the picture lists.</summary>
    public const int MaxRunning = 50;

    public const string TaskKind = "task";
    public const string SystemKind = "system";

    private static readonly string[] PendingStates =
        [TaskStateCatalog.Waiting, ScheduledState.StateName, IndexingState.StateName];

    private static readonly string[] KnownQueues = [JobQueues.Builds, JobQueues.Rebuilds, JobQueues.Tasks, JobQueues.Default];

    public async Task<JobsSnapshotDto> BuildAsync(CancellationToken ct = default)
    {
        var slow = await inputs.CurrentAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        var jobServers = monitor.Servers();
        var processing = monitor.Processing();
        var waitingQueues = monitor.Queues().ToDictionary(q => q.Queue, StringComparer.Ordinal);

        var tasks = processing.Count == 0
            ? []
            : (await query.GetLiveTasksAsync(processing.Select(job => job.Id).ToList(), ct))
                .ToDictionary(task => task.JobId, StringComparer.Ordinal);
        var pending = (await query.CountPendingAsync(PendingStates, ct))
            .ToDictionary(p => p.State, StringComparer.Ordinal);
        var ended = await query.CountEndedAsync(new TimeWindow(now - TimeSpan.FromHours(1)), ct);

        var running = processing.Select(job => Running(job, tasks.GetValueOrDefault(job.Id)))
            .OrderBy(job => job.StartedAt ?? DateTime.MaxValue)
            .ThenBy(job => job.JobId, StringComparer.Ordinal)
            .ToList();
        var servers = Servers(jobServers, running);
        var queues = QueueRows(servers, waitingQueues, now);
        var onNode = running.Where(job => job.WaitingForNode).ToList();

        var problems = JobHealthRules.Evaluate(
            new JobHealthFacts(now, queues, jobServers, running, ended.Succeeded, ended.Failed, slow),
            settings.Value.Health);
        var longRunning = problems.Where(p => p.Rule == JobHealthRules.LongRun)
            .Select(p => p.JobId).ToHashSet(StringComparer.Ordinal);

        double Age(DateTime since) => Seconds(since, now);

        JobWaitingLineDto Line(string kind, string state) => pending.TryGetValue(state, out var line)
            ? new JobWaitingLineDto(kind, line.Count, Age(line.OldestSince))
            : new JobWaitingLineDto(kind, 0, null);

        var slot = Line("slot", TaskStateCatalog.Waiting);
        var scheduled = Line("scheduled", ScheduledState.StateName);
        var indexing = Line("indexing", IndexingState.StateName);
        // A task that waits for its node holds its worker since it started
        var node = new JobWaitingLineDto("node", onNode.Count,
            onNode.Min(job => job.StartedAt) is { } oldest ? Age(oldest) : null);

        var counts = new JobCountsDto(servers.Sum(s => s.Running.Count), servers.Sum(s => s.WorkerCount),
            waitingQueues.Values.Sum(q => q.Enqueued), slot.Count, node.Count, scheduled.Count, indexing.Count,
            ended.Succeeded, ended.Failed);

        var oldestWait = queues.Where(q => q.Name != JobQueues.Rebuilds && q.LatencySeconds != null)
            .OrderByDescending(q => q.LatencySeconds)
            .Select(q => new JobOldestWaitDto(q.Name, q.LatencySeconds!.Value))
            .FirstOrDefault();

        return new JobsSnapshotDto(now, settings.Value.SnapshotIntervalSeconds, counts, oldestWait, queues,
            [slot, node, scheduled, indexing], servers,
            running.Take(MaxRunning).Select(job => job with { LongRunning = longRunning.Contains(job.JobId) }).ToList(),
            running.Count, problems);
    }

    // A job that names a server the storage no longer lists takes no worker
    private static List<JobServerDto> Servers(IReadOnlyList<JobServerFacts> servers,
        IReadOnlyList<RunningJobDto> running)
    {
        var byServer = running.Where(job => job.ServerId != null).ToLookup(job => job.ServerId!, StringComparer.Ordinal);

        return servers.OrderBy(s => s.Machine, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new JobServerDto(s.Name, s.Machine, s.Kind, s.Queues, s.Workers, s.StartedAt, s.HeartbeatAt,
                byServer[s.Name].Take(s.Workers).Select(job => job.JobId).ToList()))
            .ToList();
    }

    // The queues of the Registry, and any other one that has jobs
    private static List<JobQueueStateDto> QueueRows(IReadOnlyList<JobServerDto> servers,
        IReadOnlyDictionary<string, QueueFacts> waiting, DateTime now) =>
        KnownQueues.Union(waiting.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal)
            .Select(name =>
            {
                var workers = QueueOccupancy.Of(name,
                    servers.Select(s => new ServerLoad(s.Queues, s.WorkerCount, () => s.Running.Count)));
                var facts = waiting.GetValueOrDefault(name);
                return new JobQueueStateDto(name, workers.Busy, workers.Total,
                    facts?.Enqueued ?? 0, facts?.OldestEnqueuedAt is { } oldest ? Seconds(oldest, now) : null);
            })
            .ToList();

    private static RunningJobDto Running(MonitoredJob job, LiveTask? task)
    {
        if (task != null)
            return new RunningJobDto
            {
                JobId = job.Id, Kind = TaskKind, Name = task.ToolId, ToolId = task.ToolId, OrgSlug = task.OrgSlug,
                DsSlug = task.DsSlug, Target = task.TargetLabel ?? task.Path, UserId = task.UserId,
                Queue = job.Queue ?? task.Queue, ServerId = job.ServerId,
                // The job storage counts the wait for a node as a run, and a run that replaced a lost one as a new one
                StartedAt = task.StartedAt is { } started ? StoredStates.Utc(started) : job.StartedAt,
                ProgressPercent = task.ProgressPercent, PhaseMessage = task.PhaseMessage,
                WaitingForNode = task.WaitingForNode, RecurringJobId = job.RecurringJobId
            };

        // A build or a tool without its row is still a task
        var indexed = IndexedJobTypes.Includes(job.Job);
        var description = indexed ? null : SystemJobs.Describe(job);

        return new RunningJobDto
        {
            JobId = job.Id, Kind = indexed ? TaskKind : SystemKind, Name = description?.Name ?? job.Method,
            Target = description?.Parameter, Queue = job.Queue, ServerId = job.ServerId, StartedAt = job.StartedAt,
            RecurringJobId = job.RecurringJobId
        };
    }

    // Never negative: the two times may come from hosts whose clocks differ
    private static double Seconds(DateTime from, DateTime to) => Math.Max(0, Math.Round((to - from).TotalSeconds, 3));
}
