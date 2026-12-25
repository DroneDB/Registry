using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Exceptions;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>The query keys that narrow the admin task list, as the request sends them. An empty key filters nothing.</summary>
public sealed class TaskListFilterQuery
{
    /// <summary>Only the tasks of this tool.</summary>
    [FromQuery(Name = "toolId")]
    public string? ToolId { get; init; }

    /// <summary>Only the tasks in this state. <c>Enqueued</c> includes the tasks that wait for a processing node.</summary>
    [FromQuery(Name = "state")]
    public string? State { get; init; }

    /// <summary>Only the tasks of this user.</summary>
    [FromQuery(Name = "userId")]
    public string? UserId { get; init; }

    /// <summary><c>node</c>: only the tasks that wait for a processing node to start them.</summary>
    [FromQuery(Name = "waiting")]
    public string? Waiting { get; init; }

    /// <summary>Only the tasks whose row names this queue.</summary>
    [FromQuery(Name = "queue")]
    public string? Queue { get; init; }

    /// <summary>Only the tasks of this organization.</summary>
    [FromQuery(Name = "orgSlug")]
    public string? OrgSlug { get; init; }

    /// <summary>Only the tasks of the datasets with this slug.</summary>
    [FromQuery(Name = "dsSlug")]
    public string? DsSlug { get; init; }

    /// <summary>Only the tasks submitted to this processing node.</summary>
    [FromQuery(Name = "nodeId")]
    public string? NodeId { get; init; }

    /// <summary>Only the tasks created in a window: <c>1h</c>, <c>24h</c>, <c>7d</c>, <c>30d</c> or <c>&lt;from&gt;..&lt;to&gt;</c> (ISO 8601, UTC).</summary>
    [FromQuery(Name = "created")]
    public string? Created { get; init; }

    /// <summary>Only the tasks that succeeded or failed in a window, written as for <c>created</c>.</summary>
    [FromQuery(Name = "finished")]
    public string? Finished { get; init; }

    /// <summary><c>1</c>: only the runs longer than 95 % of the successful runs of their tool in the last 30 days.</summary>
    [FromQuery(Name = "slow")]
    public string? Slow { get; init; }

    /// <summary>Only the tasks whose path, target label, dataset slug or error message contains this text.</summary>
    [FromQuery(Name = "q")]
    public string? Q { get; init; }

    /// <summary>Only the tasks with these ids, comma separated, 50 at most.</summary>
    [FromQuery(Name = "ids")]
    public string? Ids { get; init; }
}

/// <summary>
/// Checks the filters of a request and makes the one filter the list and its count take. A refused key is a 400 that
/// names it.
/// </summary>
public sealed class TaskListFilterParser
{
    /// <summary>The most ids one request names.</summary>
    public const int MaxIds = 50;

    private const string NodeWait = "node";

    private readonly JobMetricsService _metrics;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="TaskListFilterParser"/> class.</summary>
    /// <param name="metrics">The usual run time of each tool, which the slow filter compares with.</param>
    /// <param name="time">The clock the windows are measured back from.</param>
    public TaskListFilterParser(JobMetricsService metrics, TimeProvider time)
    {
        _metrics = metrics;
        _time = time;
    }

    /// <summary>The filter of <paramref name="query"/>.</summary>
    public async Task<JobTaskFilter> ParseAsync(TaskListFilterQuery query, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var filter = new JobTaskFilter(query.ToolId, query.State, query.UserId)
        {
            WaitingForNode = Flag("waiting", query.Waiting, NodeWait),
            Queue = query.Queue,
            OrgSlug = query.OrgSlug,
            DsSlug = query.DsSlug,
            NodeId = query.NodeId,
            Created = TimeWindows.Parse("created", query.Created, now),
            Finished = TimeWindows.Parse("finished", query.Finished, now),
            Text = query.Q,
            Ids = ParseIds(query.Ids)
        };

        return Flag("slow", query.Slow, "1")
            ? filter with { Slow = new SlowRuns(now, await _metrics.RunP95Async(ct)) }
            : filter;
    }

    // A key that is either absent or its one value
    private static bool Flag(string field, string? value, string expected)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (string.Equals(value, expected, StringComparison.Ordinal)) return true;

        throw new InvalidFieldException(field, $"'{value}' is not a value of {field}. Use {expected}.");
    }

    private static string[]? ParseIds(string? value)
    {
        var ids = value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids is not { Length: > 0 }) return null;

        return ids.Length <= MaxIds
            ? ids
            : throw new InvalidFieldException("ids", $"Too many ids: {ids.Length}. The most is {MaxIds}.");
    }
}
