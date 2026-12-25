using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// The reads of the admin views over the tasks of every dataset: the filtered list, the facts of the metrics and of the
/// live picture, and the detail of one task. They share one rule of what finished in a window, so a count and the list
/// behind it agree. None loads the log, the write record or the output paths of a row.
/// </summary>
public partial class JobIndexQuery
{
    private const string FailedStateName = "Failed";
    private const string LikeEscape = @"\";

    // An open window ends here: later than any row, and a value every provider stores
    private static readonly DateTime FarFuture = new(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<EndedTask[]> GetFinishedAsync(TimeWindow window, CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(FinishedIn(window))
            .Select(x => new EndedTask(x.ToolId, x.ToolVersion, x.CurrentState == SucceededStateName, x.Queue,
                // The text is long and only tells the queue of a row whose own queue can not be trusted
                x.AttemptCount == null || x.Queue == null ? x.MethodDisplay : null,
                x.AttemptCount, x.CreatedAtUtc, x.ProcessingAtUtc,
                x.CurrentState == SucceededStateName ? x.SucceededAtUtc!.Value : x.FailedAtUtc!.Value))
            .ToArrayAsync(ct);

    public async Task<FailedTask[]> GetFailedAsync(TimeWindow window, int messageLength,
        CancellationToken ct = default)
    {
        var before = window.Before ?? FarFuture;
        return await db.JobIndices
            .AsNoTracking()
            .Where(x => x.CurrentState == FailedStateName && x.FailedAtUtc >= window.From && x.FailedAtUtc < before)
            .Select(x => new FailedTask(x.JobId, x.ToolId, x.ErrorType,
                x.ErrorMessage == null ? null : x.ErrorMessage.Substring(0, messageLength), x.FailedAtUtc!.Value,
                x.OrgSlug))
            .ToArrayAsync(ct);
    }

    public async Task<SucceededRun[]> GetSucceededRunsAsync(TimeWindow window, CancellationToken ct = default)
    {
        var before = window.Before ?? FarFuture;
        return await db.JobIndices
            .AsNoTracking()
            .Where(x => x.CurrentState == SucceededStateName && x.SucceededAtUtc >= window.From &&
                        x.SucceededAtUtc < before && x.ProcessingAtUtc != null)
            .Select(x => new SucceededRun(x.ToolId, x.ProcessingAtUtc!.Value, x.SucceededAtUtc!.Value))
            .ToArrayAsync(ct);
    }

    public async Task<CreatedTasks[]> CountCreatedAsync(TimeWindow window, CancellationToken ct = default)
        => await CreatedIn(db.JobIndices.AsNoTracking(), window)
            .GroupBy(x => new { x.OrgSlug, x.UserId })
            .Select(g => new CreatedTasks(g.Key.OrgSlug, g.Key.UserId, g.Count()))
            .ToArrayAsync(ct);

    public async Task<LiveTask[]> GetLiveTasksAsync(IReadOnlyCollection<string> jobIds, CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(x => jobIds.Contains(x.JobId))
            .Select(x => new LiveTask(x.JobId, x.OrgSlug, x.DsSlug, x.ToolId, x.UserId, x.Queue, x.TargetLabel, x.Path,
                x.ProgressPercent, x.PhaseMessage, x.WaitingForNode, x.ProcessingAtUtc))
            .ToArrayAsync(ct);

    public async Task<PendingTasks[]> CountPendingAsync(IReadOnlyCollection<string> states,
        CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(x => states.Contains(x.CurrentState))
            .GroupBy(x => x.CurrentState)
            .Select(g => new PendingTasks(g.Key, g.Count(), g.Min(x => x.LastStateChangeUtc ?? x.CreatedAtUtc)))
            .ToArrayAsync(ct);

    public async Task<EndedCounts> CountEndedAsync(TimeWindow window, CancellationToken ct = default)
    {
        var before = window.Before ?? FarFuture;
        var rows = db.JobIndices.AsNoTracking();

        // Two range reads of one statement: a single condition over both states would walk every ended row
        var counts = await rows
            .Where(x => x.CurrentState == SucceededStateName && x.SucceededAtUtc >= window.From &&
                        x.SucceededAtUtc < before)
            .Select(x => true)
            .Concat(rows
                .Where(x => x.CurrentState == FailedStateName && x.FailedAtUtc >= window.From && x.FailedAtUtc < before)
                .Select(x => false))
            .GroupBy(succeeded => succeeded)
            .Select(g => new { Succeeded = g.Key, Count = g.Count() })
            .ToArrayAsync(ct);

        return new EndedCounts(counts.Where(c => c.Succeeded).Sum(c => c.Count),
            counts.Where(c => !c.Succeeded).Sum(c => c.Count));
    }

    public async Task<SlotUse[]> CountSlotUseAsync(CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(UserTasks.CountTowardLimits)
            .GroupBy(x => new { x.OrgSlug, x.UserId, Waiting = x.CurrentState == TaskStateCatalog.Waiting })
            .Select(g => new SlotUse(g.Key.OrgSlug, g.Key.UserId!, g.Key.Waiting, g.Count()))
            .ToArrayAsync(ct);

    public async Task<NodeTasks[]> CountNodeTasksAsync(CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(x => x.CurrentState == ProcessingState && x.NodeId != null)
            .GroupBy(x => new { x.NodeId, x.NodeSource, x.NodeLabel, x.WaitingForNode })
            .Select(g => new NodeTasks(g.Key.NodeId!, g.Key.NodeSource, g.Key.NodeLabel, g.Key.WaitingForNode, g.Count()))
            .ToArrayAsync(ct);

    public async Task<IReadOnlySet<string>> GetExistingAsync(IReadOnlyCollection<string> jobIds,
        CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(x => jobIds.Contains(x.JobId))
            .Select(x => x.JobId)
            .ToHashSetAsync(StringComparer.Ordinal, ct);

    public async Task<TaskFacts?> GetFactsAsync(string jobId, CancellationToken ct = default)
        => await db.JobIndices
            .AsNoTracking()
            .Where(x => x.JobId == jobId)
            .Select(x => new TaskFacts(x.JobId, x.OrgSlug, x.DsSlug, x.CurrentState, x.ToolId, x.ParentJobId,
                x.WorkflowExecutionId, x.RequestHash, x.AttemptCount, x.WorkerServerId, x.ErrorType, x.ErrorMessage, x.CreatedAtUtc,
                x.ProcessingAtUtc, x.SucceededAtUtc, x.FailedAtUtc, x.DeletedAtUtc))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<RelatedTask>> GetRelatedAsync(TaskFacts task, int take,
        CancellationToken ct = default)
    {
        var related = new List<RelatedTask>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { task.JobId };

        // One indexed read per relation: the alternatives in one condition would not use the indexes
        async Task AddAsync(string relation, Expression<Func<JobIndex, bool>> match)
        {
            if (related.Count >= take) return;

            var rows = await db.JobIndices
                .AsNoTracking()
                .Where(match)
                // By the key, which every index ends with: the order costs no sort and keeps the index of the condition
                .OrderBy(x => x.JobId)
                .Take(take)
                .Select(x => new RelatedTask(relation, x.JobId, x.ToolId, x.CurrentState, x.TargetLabel ?? x.Path,
                    x.OrgSlug, x.DsSlug))
                .ToListAsync(ct);
            related.AddRange(rows.Where(r => seen.Add(r.JobId)).Take(take - related.Count));
        }

        if (task.ParentJobId is { } parent)
            await AddAsync("parent", x => x.JobId == parent);
        await AddAsync("child", x => x.ParentJobId == task.JobId);
        if (task.WorkflowExecutionId is { } workflow)
            await AddAsync("sibling", x => x.WorkflowExecutionId == workflow);

        return related;
    }

    private IQueryable<JobIndex> Filtered(JobTaskFilter filter)
    {
        var q = db.JobIndices.AsNoTracking();

        if (!string.IsNullOrEmpty(filter.ToolId))
            q = q.Where(x => x.ToolId == filter.ToolId);
        if (!string.IsNullOrEmpty(filter.State))
            q = WhereState(q, filter.State);
        if (!string.IsNullOrEmpty(filter.UserId))
            q = q.Where(x => x.UserId == filter.UserId);
        if (filter.WaitingForNode)
            q = q.Where(x => x.CurrentState == ProcessingState && x.WaitingForNode);
        if (!string.IsNullOrEmpty(filter.Queue))
            q = q.Where(x => x.Queue == filter.Queue);
        if (!string.IsNullOrEmpty(filter.OrgSlug))
            q = q.Where(x => x.OrgSlug == filter.OrgSlug);
        if (!string.IsNullOrEmpty(filter.DsSlug))
            q = q.Where(x => x.DsSlug == filter.DsSlug);
        if (!string.IsNullOrEmpty(filter.NodeId))
            q = q.Where(x => x.NodeId == filter.NodeId);
        if (filter.Created is { } created)
            q = CreatedIn(q, created);
        if (filter.Finished is { } finished)
            q = q.Where(FinishedIn(finished));
        if (filter.Slow is { } slow)
            q = q.Where(SlowerThanUsual(slow));
        if (!string.IsNullOrEmpty(filter.Text))
            q = Containing(q, filter.Text);
        if (filter.Ids is { } ids)
            q = q.Where(x => ids.Contains(x.JobId));

        return q;
    }

    private static IQueryable<JobIndex> CreatedIn(IQueryable<JobIndex> q, TimeWindow window)
    {
        var before = window.Before ?? FarFuture;
        return q.Where(x => x.CreatedAtUtc >= window.From && x.CreatedAtUtc < before);
    }

    // The end that counts is the one of the present state: a row may keep the stamp of an earlier attempt
    private static Expression<Func<JobIndex, bool>> FinishedIn(TimeWindow window)
    {
        var from = window.From;
        var before = window.Before ?? FarFuture;
        return x => (x.CurrentState == SucceededStateName && x.SucceededAtUtc >= from && x.SucceededAtUtc < before)
                    || (x.CurrentState == FailedStateName && x.FailedAtUtc >= from && x.FailedAtUtc < before);
    }

    // One alternative per tool, each with its own run time, on the one row of the query (EF inlines the invocations)
    private static Expression<Func<JobIndex, bool>> SlowerThanUsual(SlowRuns slow)
    {
        var job = Expression.Parameter(typeof(JobIndex), "j");
        var body = slow.SecondsByTool
            .Select(tool => (Expression)Expression.Invoke(SlowRunOf(tool.Key, tool.Value, slow.Now), job))
            .Aggregate((Expression)Expression.Constant(false), Expression.OrElse);
        return Expression.Lambda<Func<JobIndex, bool>>(body, job);
    }

    private static Expression<Func<JobIndex, bool>> SlowRunOf(string toolId, double seconds, DateTime now)
    {
        var startedBefore = now.AddSeconds(-seconds);
        // Added to a column in milliseconds: MySQL takes a number of seconds as a whole one
        var milliseconds = seconds * 1000;
        return x => x.ToolId == toolId &&
                    // A task that waits for its node has not started to run
                    ((x.CurrentState == ProcessingState && !x.WaitingForNode && x.ProcessingAtUtc < startedBefore)
                     || (x.CurrentState == SucceededStateName && x.SucceededAtUtc > x.ProcessingAtUtc!.Value.AddMilliseconds(milliseconds))
                     || (x.CurrentState == FailedStateName && x.FailedAtUtc > x.ProcessingAtUtc!.Value.AddMilliseconds(milliseconds)));
    }

    // LIKE ignores the letter case by itself: the collations of the columns on MySQL, ASCII letters on SQLite
    private static IQueryable<JobIndex> Containing(IQueryable<JobIndex> q, string text)
    {
        var literal = text
            .Replace(LikeEscape, LikeEscape + LikeEscape)
            .Replace("%", LikeEscape + "%")
            .Replace("_", LikeEscape + "_");
        var pattern = $"%{literal}%";
        return q.Where(x => EF.Functions.Like(x.Path!, pattern, LikeEscape)
                            || EF.Functions.Like(x.TargetLabel!, pattern, LikeEscape)
                            || EF.Functions.Like(x.DsSlug, pattern, LikeEscape)
                            || EF.Functions.Like(x.ErrorMessage!, pattern, LikeEscape));
    }
}
