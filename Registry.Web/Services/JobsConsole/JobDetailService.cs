using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// Everything about one job, task or system job: what the job storage still has of it, and the task history, which
/// outlives it.
/// </summary>
public sealed class JobDetailService(IJobsMonitor monitor, IJobIndexQuery query, AdminTasksManager admin,
    JobMetricsService metrics)
{
    public const int MaxRelations = 50;
    public const int MaxConsoleLines = 2000;

    private const string HistorySource = "history";
    private const string IndexSource = "index";
    private const string CreatedStep = "Created";
    private const string WaitedStep = "Waited";

    /// <exception cref="NotFoundException">Neither the job storage nor the task history has the job (404).</exception>
    public async Task<JobDetailDto> GetAsync(string jobId, CancellationToken ct = default)
    {
        // The job storage first: a job that ends between the two reads has its row already updated
        var record = monitor.Job(jobId);
        var task = await query.GetFactsAsync(jobId, ct);
        if (record == null && task == null)
            throw new NotFoundException($"Job '{jobId}' not found.");

        // A build or a tool is a task, also when the history no longer has its row
        var isTask = task != null || IndexedJobTypes.Includes(record!.Summary.Job);
        var system = isTask ? null : SystemJobsService.ToDto(record!.Summary, SystemJobs.Describe(record.Summary));

        AdminTaskSummaryDto? row = null;
        IReadOnlyList<RelatedTask> related = [];
        double? toolRunP95 = null;
        if (task != null)
        {
            row = (await admin.ListAsync(new JobTaskFilter { Ids = [jobId] }, 0, 1, ct: ct)).Items is [var found, ..] ? found : null;
            related = await query.GetRelatedAsync(task, MaxRelations, ct);
            if ((await metrics.RunP95Async(ct)).TryGetValue(task.ToolId, out var p95))
                toolRunP95 = p95;
        }

        var history = record is { History.Count: > 0 };

        return new JobDetailDto(
            jobId,
            isTask ? JobsSnapshotService.TaskKind : JobsSnapshotService.SystemKind,
            task?.State ?? record!.Summary.State,
            task?.ToolId ?? system?.Name ?? record!.Summary.Method,
            row,
            system,
            Timeline(history ? record!.History.Select(s => (s.State, s.At)).ToList() : FromIndex(task)),
            history ? HistorySource : IndexSource,
            Error(task, record?.Failure),
            record == null ? [] : Parameters(record),
            related.Select(r => new JobRelationDto(r.Relation, r.JobId, r.ToolId, r.State, r.Target, r.OrgSlug,
                r.DsSlug)).ToList(),
            new JobRunDto(record?.Summary.ServerId ?? task?.WorkerServerId, task?.AttemptCount, task?.RequestHash,
                toolRunP95),
            // A task shows its own log, not this one
            system == null ? null : monitor.Console(record!, MaxConsoleLines)
                .Select(line => new JobConsoleLineDto(line.At, line.Text)).ToList(),
            record != null);
    }

    // Each step lasts until the next one; how long the last one lasts is not known yet, or has no meaning
    private static List<JobTimelineStepDto> Timeline(List<(string State, DateTime At)> steps) =>
        steps.Select((step, i) => new JobTimelineStepDto(step.State, step.At,
                i + 1 < steps.Count ? Math.Max(0, Math.Round((steps[i + 1].At - step.At).TotalSeconds, 3)) : null))
            .ToList();

    // The task history keeps the submission, the last start and the end: what came between is one wait
    private static List<(string State, DateTime At)> FromIndex(TaskFacts? task)
    {
        if (task == null) return [];

        var end = task.State == SucceededState.StateName ? task.SucceededAt
            : task.State == FailedState.StateName ? task.FailedAt
            : task.State == DeletedState.StateName ? task.DeletedAt
            : null;

        var steps = new List<(string State, DateTime At)>
        {
            (CreatedStep, task.CreatedAt), (WaitedStep, task.CreatedAt)
        };
        if (task.StartedAt is { } started && !(started > end))
            steps.Add((ProcessingState.StateName, started));
        if (end is { } at)
            steps.Add((task.State, at));
        return steps;
    }

    // The message any reader of the task sees; the type and the stack are the technical details
    private static JobErrorDto? Error(TaskFacts? task, JobFailure? failure)
    {
        var message = task?.ErrorMessage ??
                      (failure?.Message is { } text ? JobLogText.UserMessage(text, null) : null);
        var type = failure?.Type ?? task?.ErrorType;

        return message == null && type == null && failure?.StackTrace == null
            ? null
            : new JobErrorDto(message, type, failure?.StackTrace);
    }

    private static List<JobParameterDto> Parameters(JobRecord record) =>
        JobArgumentRenderer.Render(record.Summary.Job, record.Origin, record.RawArguments)
            .Select(p => new JobParameterDto(p.Label, p.Value, p.Link is { } link
                ? new JobLinkDto(link.Kind.ToString().ToLowerInvariant(), link.OrgSlug, link.DsSlug, link.Path,
                    link.UserId, link.RecurringJobId)
                : null))
            .ToList();
}
