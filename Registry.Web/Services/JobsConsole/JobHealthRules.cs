using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What the health rules judge.</summary>
/// <param name="Now">The present, UTC.</param>
/// <param name="Queues">The queues with their workers and latency.</param>
/// <param name="Servers">The job servers.</param>
/// <param name="Running">Every running job, not only the listed ones.</param>
/// <param name="SucceededLastHour">The tasks that succeeded in the last hour.</param>
/// <param name="FailedLastHour">The tasks that failed in the last hour.</param>
/// <param name="Slow">The inputs that change slowly.</param>
public sealed record JobHealthFacts(
    DateTime Now,
    IReadOnlyList<JobQueueStateDto> Queues,
    IReadOnlyList<JobServerFacts> Servers,
    IReadOnlyList<RunningJobDto> Running,
    int SucceededLastHour,
    int FailedLastHour,
    SlowHealthFacts Slow);

/// <summary>
/// The problems of the job system: one per subject and rule, at its highest level. The thresholds are settings
/// (<see cref="JobHealthSettings"/>).
/// </summary>
public static class JobHealthRules
{
    public const string Warning = "warning";
    public const string Failure = "failure";

    public const string QueueWithoutServer = "queue-without-server";
    public const string ServerHeartbeat = "server-heartbeat";
    public const string HostLost = "host-lost";
    public const string QueueLatency = "queue-latency";
    public const string LongRun = "long-run";
    public const string FailureRate = "failure-rate";
    public const string RecurringLate = "recurring-late";
    public const string RecurringNotScheduled = "recurring-not-scheduled";
    public const string RecurringFailed = "recurring-failed";
    public const string IdHeadroom = "id-headroom";
    public const string DiskSpace = "disk-space";

    /// <summary>The subject of the failure rate, which is one of all the tasks.</summary>
    private const string Tasks = "tasks";

    public static IReadOnlyList<JobProblemDto> Evaluate(JobHealthFacts facts, JobHealthSettings settings) =>
    [
        .. Queues(facts, settings),
        .. Servers(facts, settings),
        .. Hosts(facts, settings),
        .. LongRuns(facts, settings),
        .. Failures(facts, settings),
        .. Recurring(facts, settings),
        .. Tables(facts, settings),
        .. Disks(facts, settings)
    ];

    private static IEnumerable<JobProblemDto> Queues(JobHealthFacts facts, JobHealthSettings settings)
    {
        foreach (var queue in facts.Queues)
        {
            if (queue.TotalWorkers == 0)
                yield return new JobProblemDto(QueueWithoutServer, Failure, queue.Name);

            // A background rebuild waits by design
            if (queue.Name != JobQueues.Rebuilds && queue.LatencySeconds is { } latency &&
                Above(latency, TimeSpan.FromMinutes(settings.QueueLatencyWarningMinutes).TotalSeconds,
                    TimeSpan.FromMinutes(settings.QueueLatencyFailureMinutes).TotalSeconds) is { } over)
                yield return new JobProblemDto(QueueLatency, over.Level, queue.Name, latency, over.Limit);
        }
    }

    private static IEnumerable<JobProblemDto> Servers(JobHealthFacts facts, JobHealthSettings settings)
    {
        foreach (var server in facts.Servers)
        {
            if (server.HeartbeatAt is not { } heartbeat) continue;

            var age = (facts.Now - heartbeat).TotalSeconds;
            if (Above(age, TimeSpan.FromMinutes(settings.ServerHeartbeatWarningMinutes).TotalSeconds,
                    TimeSpan.FromMinutes(settings.ServerHeartbeatFailureMinutes).TotalSeconds) is { } over)
                yield return new JobProblemDto(ServerHeartbeat, over.Level, server.Name, age, over.Limit);
        }
    }

    /// <summary>Whether a job host that last wrote its row at <paramref name="updatedAt"/> is lost.</summary>
    public static bool IsLost(DateTime updatedAt, DateTime now, JobHealthSettings settings) =>
        now - updatedAt > TimeSpan.FromMinutes(settings.HostLostMinutes);

    private static IEnumerable<JobProblemDto> Hosts(JobHealthFacts facts, JobHealthSettings settings) =>
        facts.Slow.Hosts.Where(host => IsLost(host.UpdatedAtUtc, facts.Now, settings))
            .Select(host => new JobProblemDto(HostLost, Warning, host.Machine,
                (facts.Now - host.UpdatedAtUtc).TotalSeconds,
                TimeSpan.FromMinutes(settings.HostLostMinutes).TotalSeconds));

    private static IEnumerable<JobProblemDto> LongRuns(JobHealthFacts facts, JobHealthSettings settings)
    {
        var withoutP95 = TimeSpan.FromHours(settings.LongRunWithoutP95Hours).TotalSeconds;
        var minimum = TimeSpan.FromMinutes(settings.LongRunMinimumMinutes).TotalSeconds;

        foreach (var job in facts.Running)
        {
            // A task that waits for its processing node has not started to run
            if (job.WaitingForNode || job.StartedAt is not { } started) continue;

            var limit = job.ToolId != null && facts.Slow.RunP95.TryGetValue(job.ToolId, out var p95)
                ? Math.Max(settings.LongRunFactor * p95, minimum)
                : withoutP95;
            var run = (facts.Now - started).TotalSeconds;
            if (run > limit)
                yield return new JobProblemDto(LongRun, Warning, job.Name, run, limit, job.JobId);
        }
    }

    private static IEnumerable<JobProblemDto> Failures(JobHealthFacts facts, JobHealthSettings settings)
    {
        var finished = facts.SucceededLastHour + facts.FailedLastHour;
        if (finished == 0) yield break;

        var rate = (double)facts.FailedLastHour / finished;
        // In whole numbers: a rate that is exactly the threshold is not above it
        bool Over(int percent, int fewest) =>
            facts.FailedLastHour * 100L > (long)percent * finished && facts.FailedLastHour >= fewest;

        if (Over(settings.FailureRateFailurePercent, settings.FailureRateFailureMinimumFailures))
            yield return new JobProblemDto(FailureRate, Failure, Tasks, rate,
                settings.FailureRateFailurePercent / 100.0);
        else if (Over(settings.FailureRateWarningPercent, settings.FailureRateWarningMinimumFailures))
            yield return new JobProblemDto(FailureRate, Warning, Tasks, rate,
                settings.FailureRateWarningPercent / 100.0);
    }

    private static IEnumerable<JobProblemDto> Recurring(JobHealthFacts facts, JobHealthSettings settings)
    {
        var late = TimeSpan.FromMinutes(settings.RecurringLateMinutes).TotalSeconds;

        foreach (var job in facts.Slow.Recurring)
        {
            if (job.Status == RecurringJobsReader.Disabled) continue;

            if (job.Status == RecurringJobsReader.NotScheduled)
                yield return new JobProblemDto(RecurringNotScheduled, Failure, job.Id, Detail: job.ScheduleError);
            else if (job.NextRun is { } next && (facts.Now - next).TotalSeconds > late)
                yield return new JobProblemDto(RecurringLate, Warning, job.Id, (facts.Now - next).TotalSeconds, late,
                    Detail: job.Error);

            if (job.Outcome == RecurringJobsReader.Failed)
                yield return new JobProblemDto(RecurringFailed, Warning, job.Id, Detail: job.Error);
        }
    }

    /// <summary>
    /// The level of a table that has <paramref name="used"/> of its ids in use (0 to 1), with the level it reached; null
    /// while it has ids enough.
    /// </summary>
    public static (string Level, double Limit)? IdLevel(double used, JobHealthSettings settings)
    {
        var warning = settings.IdHeadroomWarningPercent / 100.0;
        var failure = settings.IdHeadroomFailurePercent / 100.0;
        return used >= failure ? (Failure, failure) : used >= warning ? (Warning, warning) : null;
    }

    private static IEnumerable<JobProblemDto> Tables(JobHealthFacts facts, JobHealthSettings settings)
    {
        foreach (var table in facts.Slow.Tables)
        {
            var used = (double)table.NextId / table.MaxId;
            if (IdLevel(used, settings) is { } over)
                yield return new JobProblemDto(IdHeadroom, over.Level, table.Table, used, over.Limit);
        }
    }

    private static IEnumerable<JobProblemDto> Disks(JobHealthFacts facts, JobHealthSettings settings)
    {
        var limit = settings.DiskFreeWarningPercent / 100.0;

        return facts.Slow.Disks
            .Where(disk => disk.TotalBytes > 0 && (double)disk.FreeBytes / disk.TotalBytes <= limit)
            .Select(disk => new JobProblemDto(DiskSpace, Warning, disk.Name, (double)disk.FreeBytes / disk.TotalBytes,
                limit));
    }

    // The level of a value that must stay under two limits, with the limit it passed; null when it is under both
    private static (string Level, double Limit)? Above(double value, double warning, double failure) =>
        value > failure ? (Failure, failure) : value > warning ? (Warning, warning) : null;
}
