using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What the series of the metrics are split by.</summary>
internal enum MetricsGroup
{
    Kind,
    Queue,
    Tool
}

/// <summary>A range of the metrics and the width of its buckets: the only pairs there are.</summary>
internal sealed record MetricsRange(string Name, TimeSpan Bucket, int Buckets)
{
    private static readonly MetricsRange[] All =
    [
        new("60m", TimeSpan.FromMinutes(1), 60),
        new("24h", TimeSpan.FromHours(1), 24),
        new("7d", TimeSpan.FromHours(6), 28),
        new("30d", TimeSpan.FromDays(1), 30)
    ];

    private const string DefaultName = "24h";

    /// <summary>The range of a request; <paramref name="bucket"/>, in seconds, can only repeat the width of the range.</summary>
    /// <exception cref="InvalidFieldException">The range or the bucket is refused (400).</exception>
    public static MetricsRange Parse(string? range, string? bucket)
    {
        var name = string.IsNullOrEmpty(range) ? DefaultName : range;
        var found = All.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal))
                    ?? throw new InvalidFieldException("range",
                        $"'{range}' is not a range. Use one of: {string.Join(", ", All.Select(r => r.Name))}.");

        var seconds = (int)found.Bucket.TotalSeconds;
        if (!string.IsNullOrEmpty(bucket) && bucket != seconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidFieldException("bucket", $"'{bucket}' is not the bucket of the range {found.Name}. Use {seconds}.");

        return found;
    }

    /// <summary>The first instant of the first bucket: the buckets are aligned to UTC and the last one holds now.</summary>
    public DateTime FirstBucket(DateTime now) =>
        new DateTime(now.Ticks - now.Ticks % Bucket.Ticks, DateTimeKind.Utc) - (Buckets - 1) * Bucket;
}

/// <summary>The figures of the metrics, computed from the tasks that ended.</summary>
internal static class JobMetricsMath
{
    private const string BuildKind = "build";
    private const string TaskKind = "task";
    private const int TopCount = 5;

    /// <exception cref="InvalidFieldException">The group is refused (400).</exception>
    public static MetricsGroup ParseGroup(string? group) => group switch
    {
        null or "" or "kind" => MetricsGroup.Kind,
        "queue" => MetricsGroup.Queue,
        "tool" => MetricsGroup.Tool,
        _ => throw new InvalidFieldException("group", $"'{group}' is not a group. Use one of: kind, queue, tool.")
    };

    /// <summary>
    /// The queue of a task. A row from before the attempts were counted may name a queue its job never ran on, so
    /// there the job decides; otherwise the row does.
    /// </summary>
    public static string QueueOf(EndedTask task, BuildQueueRoutingFilter routing)
    {
        string? Derived() => routing.QueueFor(task.MethodDisplay, task.ToolId, task.ToolVersion);

        return (task.AttemptCount is null ? Derived() ?? task.Queue : task.Queue ?? Derived()) ?? JobQueues.Default;
    }

    public static JobMetricsDto Series(MetricsRange range, MetricsGroup group, DateTime first,
        IEnumerable<EndedTask> tasks, BuildQueueRoutingFilter routing)
    {
        Func<EndedTask, string> keyOf = group switch
        {
            MetricsGroup.Kind => t => t.ToolId == HeavyToolIds.Build ? BuildKind : TaskKind,
            MetricsGroup.Queue => t => QueueOf(t, routing),
            _ => t => t.ToolId
        };
        var succeeded = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var failed = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
        var waits = Enumerable.Range(0, range.Buckets).Select(_ => new List<double>()).ToArray();

        foreach (var task in tasks)
        {
            // A host whose clock is ahead may stamp an end in a bucket that has not started: it counts in the present one
            var bucket = (int)Math.Min((task.FinishedAt - first).Ticks / range.Bucket.Ticks, range.Buckets - 1);
            var series = task.Succeeded ? succeeded : failed;
            var key = keyOf(task);
            if (!series.TryGetValue(key, out var values))
                series[key] = values = new int[range.Buckets];
            values[bucket]++;

            if (WaitOf(task) is { } wait)
                waits[bucket].Add(wait);
        }

        return new JobMetricsDto(range.Name, (int)range.Bucket.TotalSeconds, group.ToString().ToLowerInvariant(),
            [.. Enumerable.Range(0, range.Buckets).Select(i => first + i * range.Bucket)],
            Sealed(succeeded), Sealed(failed), [.. waits.Select(w => Percentile.Of(w, 95))]);

        static JobSeriesDto[] Sealed(SortedDictionary<string, int[]> series) =>
            [.. series.Select(s => new JobSeriesDto(s.Key, s.Value))];
    }

    public static JobPercentilesDto Percentiles(IReadOnlyCollection<EndedTask> tasks)
    {
        var waits = tasks.Select(WaitOf).OfType<double>().ToList();
        var runs = tasks.Where(t => t.StartedAt != null)
            .Select(t => Seconds(t.StartedAt!.Value, t.FinishedAt)).ToList();
        return new JobPercentilesDto(tasks.Count, Percentile.Of(waits, 50), Percentile.Of(waits, 95),
            Percentile.Of(runs, 50), Percentile.Of(runs, 95));
    }

    /// <summary>The run time that 95 % of the successful runs of each tool stay under, for the tools with enough runs.</summary>
    public static IReadOnlyDictionary<string, double> RunP95(IEnumerable<SucceededRun> runs, int fewestRuns) =>
        runs.GroupBy(r => r.ToolId, r => Seconds(r.StartedAt, r.FinishedAt), StringComparer.Ordinal)
            .Where(g => g.Count() >= fewestRuns)
            .ToDictionary(g => g.Key, g => Percentile.Of([.. g], 95)!.Value, StringComparer.Ordinal);

    /// <summary>
    /// The queues of the console, in its order, then any other a row names: the ends since <paramref name="lastHour"/>
    /// and the percentiles of all <paramref name="tasks"/> (null for a queue without any).
    /// </summary>
    public static IReadOnlyList<QueueMetricsDto> Queues(IEnumerable<EndedTask> tasks, DateTime lastHour,
        BuildQueueRoutingFilter routing)
    {
        var byQueue = tasks.ToLookup(t => QueueOf(t, routing), StringComparer.Ordinal);
        string[] known = [JobQueues.Builds, JobQueues.Rebuilds, JobQueues.Tasks, JobQueues.Default];

        return
        [
            .. known.Union(byQueue.Select(g => g.Key).Order(StringComparer.Ordinal), StringComparer.Ordinal)
                .Select(queue =>
                {
                    var rows = byQueue[queue].ToList();
                    var recent = rows.Where(t => t.FinishedAt >= lastHour).ToList();
                    return new QueueMetricsDto(queue, recent.Count(t => t.Succeeded), recent.Count(t => !t.Succeeded),
                        rows.Count == 0 ? null : Percentiles(rows));
                })
        ];
    }

    public static IReadOnlyList<FailingToolDto> FailingTools(IEnumerable<EndedTask> tasks) =>
    [
        .. Top(tasks.Where(t => !t.Succeeded).Select(t => (t.ToolId, 1)))
            .Select(t => new FailingToolDto(t.Key, t.Count))
    ];

    public static IReadOnlyList<ToolPercentilesDto> Tools(IEnumerable<EndedTask> tasks) =>
    [
        .. tasks.GroupBy(t => t.ToolId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var p = Percentiles([.. g]);
                return new ToolPercentilesDto(g.Key, p.Count, p.WaitP50, p.WaitP95, p.RunP50, p.RunP95);
            })
    ];

    /// <summary>The names with the largest totals, largest first.</summary>
    public static IEnumerable<(string Key, int Count)> Top(IEnumerable<(string Key, int Count)> counts) =>
        counts.GroupBy(c => c.Key, c => c.Count, StringComparer.Ordinal)
            .Select(g => (g.Key, Count: g.Sum()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(TopCount);

    // Only of a task that started once: the wait of a later attempt would include the earlier ones
    private static double? WaitOf(EndedTask task) =>
        task is { AttemptCount: 1, StartedAt: { } started } ? Seconds(task.CreatedAt, started) : null;

    // Never negative: the two stamps may come from two hosts whose clocks differ
    private static double Seconds(DateTime from, DateTime to) => Math.Max(0, Math.Round((to - from).TotalSeconds, 3));
}
