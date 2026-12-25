using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The history figures of the tasks, computed from the job index and kept in the process for a short while: an answer
/// for a minute, the usual run time of the tools for an hour. Callers that ask for the same figures at once share one
/// computation, so the number of open consoles does not change the load on the database.
/// </summary>
public sealed class JobMetricsService : IDisposable
{
    /// <summary>The fewest successful runs that tell the usual run time of a tool.</summary>
    public const int MinRunsForP95 = 20;

    private const string CachePrefix = "jobs-metrics:";

    private static readonly TimeSpan AnswerLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RunP95Lifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan RunP95Window = TimeSpan.FromDays(30);
    private static readonly TimeSpan TopWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan SlowQuery = TimeSpan.FromSeconds(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMemoryCache _cache;
    private readonly BuildQueueRoutingFilter _routing;
    private readonly TimeProvider _time;
    private readonly ILogger<JobMetricsService> _log;
    private readonly SingleFlight<object> _flights = new();
    private readonly HourlyCostLog _queryCost;

    /// <summary>Initializes a new instance of the <see cref="JobMetricsService"/> class.</summary>
    /// <param name="scopes">A shared computation reads in a scope of its own, whoever started it.</param>
    /// <param name="cache">Keeps the answers.</param>
    /// <param name="routing">The queue of a row that does not tell it.</param>
    /// <param name="time">The clock of the windows and of the age of the answers.</param>
    /// <param name="log">The log of the slow queries and of their cost.</param>
    public JobMetricsService(IServiceScopeFactory scopes, IMemoryCache cache, BuildQueueRoutingFilter routing,
        TimeProvider time, ILogger<JobMetricsService> log)
    {
        _scopes = scopes;
        _cache = cache;
        _routing = routing;
        _time = time;
        _log = log;
        _queryCost = new HourlyCostLog("Metrics queries of the jobs console", time, log);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The tasks that ended in each bucket of a range, split by kind, queue or tool.</summary>
    /// <param name="range"><c>60m</c>, <c>24h</c> (default), <c>7d</c> or <c>30d</c>.</param>
    /// <param name="bucket">Empty, or the width of the buckets of the range in seconds.</param>
    /// <param name="group"><c>kind</c> (default), <c>queue</c> or <c>tool</c>.</param>
    /// <param name="ct">Ends the wait of this caller.</param>
    /// <exception cref="Exceptions.InvalidFieldException">A value is refused (400).</exception>
    public Task<JobMetricsDto> SeriesAsync(string? range, string? bucket, string? group, CancellationToken ct = default)
    {
        var window = MetricsRange.Parse(range, bucket);
        var split = JobMetricsMath.ParseGroup(group);

        return CachedAsync($"series:{window.Name}:{split}", AnswerLifetime, async token =>
        {
            var first = window.FirstBucket(Now);
            var tasks = await FinishedSinceAsync(first, token);
            return JobMetricsMath.Series(window, split, first, tasks, _routing);
        }, ct);
    }

    /// <summary>
    /// For each tool, the run time in seconds that 95 % of its successful runs of the last 30 days stayed under. A tool
    /// with fewer than <see cref="MinRunsForP95"/> such runs is left out.
    /// </summary>
    public Task<IReadOnlyDictionary<string, double>> RunP95Async(CancellationToken ct = default) =>
        CachedAsync("run-p95", RunP95Lifetime, async token =>
        {
            var window = new TimeWindow(Now - RunP95Window);
            var runs = await QueryAsync("runs", index => index.GetSucceededRunsAsync(window, token));
            return JobMetricsMath.RunP95(runs, MinRunsForP95);
        }, ct);

    /// <summary>Per queue: the ends of the last hour, and the wait and run of the tasks that ended in the last 24 hours.</summary>
    public Task<IReadOnlyList<QueueMetricsDto>> QueuesAsync(CancellationToken ct = default) =>
        CachedAsync("queues", AnswerLifetime, async token =>
        {
            var now = Now;
            var tasks = await FinishedSinceAsync(now - TopWindow, token);
            return JobMetricsMath.Queues(tasks, now - TimeSpan.FromHours(1), _routing);
        }, ct);

    /// <summary>The failures, the busiest organizations and users and the figures per tool of the last 24 hours.</summary>
    public async Task<JobMetricsTopDto> TopAsync(CancellationToken ct = default)
    {
        var top = await CachedAsync("top", AnswerLifetime, ComputeTopAsync, ct);
        var runs = await RunP95Async(ct);
        return top with { BuildRunP95 = runs.TryGetValue(HeavyToolIds.Build, out var build) ? build : null };
    }

    private async Task<JobMetricsTopDto> ComputeTopAsync(CancellationToken ct)
    {
        var window = new TimeWindow(Now - TopWindow);
        var tasks = await QueryAsync("finished tasks", index => index.GetFinishedAsync(window, ct));
        var created = await QueryAsync("created tasks", index => index.CountCreatedAsync(window, ct));

        var organizations = JobMetricsMath.Top(created.Select(c => (c.OrgSlug, c.Count)))
            .Select(o => new OrganizationActivityDto(o.Key, o.Count));
        var users = JobMetricsMath.Top(created.Where(c => UserTasks.IsUser(c.UserId)).Select(c => (c.UserId!, c.Count)))
            .ToArray();
        var names = await _scopes.RunAsync<TaskUserNames, IReadOnlyDictionary<string, string>>(
            resolver => resolver.ResolveAsync(users.Select(u => u.Key), ct));

        return new JobMetricsTopDto(
            tasks.Count(t => !t.Succeeded),
            JobMetricsMath.FailingTools(tasks),
            [.. organizations],
            [.. users.Select(u => new UserActivityDto(u.Key, names.GetValueOrDefault(u.Key), u.Count))],
            BuildRunP95: null,
            JobMetricsMath.Tools(tasks));
    }

    private Task<EndedTask[]> FinishedSinceAsync(DateTime from, CancellationToken ct) =>
        QueryAsync("finished tasks", index => index.GetFinishedAsync(new TimeWindow(from), ct));

    // One read of the job index, timed: a slow one is logged at once, the cost of all of them once an hour
    private async Task<T[]> QueryAsync<T>(string what, Func<IJobIndexQuery, Task<T[]>> read)
    {
        var start = _time.GetTimestamp();
        var rows = await _scopes.RunAsync(read);
        var elapsed = _time.GetElapsedTime(start);

        _queryCost.Add(elapsed);
        if (elapsed > SlowQuery)
            _log.LogWarning("The metrics query of the {Query} took {ElapsedMs:F0} ms for {Rows} rows",
                what, elapsed.TotalMilliseconds, rows.Length);
        return rows;
    }

    // The age is checked against the injected clock; the expiry of the cache entry only frees the memory
    private async Task<T> CachedAsync<T>(string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> compute,
        CancellationToken ct) where T : class
    {
        var cacheKey = CachePrefix + key;

        T? Fresh() => _cache.TryGetValue(cacheKey, out (T Value, DateTimeOffset At) kept) &&
                      _time.GetUtcNow() - kept.At < lifetime
            ? kept.Value
            : null;

        if (Fresh() is { } hit)
            return hit;

        return (T)await _flights.RunAsync(cacheKey, async flight =>
        {
            // A computation that ended between the miss and this one has stored its answer
            if (Fresh() is { } again)
                return again;

            var at = _time.GetUtcNow();
            var value = await compute(flight.Token);
            _cache.Set(cacheKey, (value, at), lifetime);
            return value;
        }, ct);
    }

    /// <inheritdoc />
    public void Dispose() => _queryCost.Dispose();
}
