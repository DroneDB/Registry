using System;
using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>A job of the Registry that is no task, as the list and the detail show it.</summary>
/// <param name="JobId">The Hangfire id.</param>
/// <param name="State">The Hangfire state.</param>
/// <param name="Type"><c>recurring</c>, <c>email</c>, <c>cleanup</c> or <c>other</c>.</param>
/// <param name="Name">What the job does.</param>
/// <param name="Parameter">What it does it to: a dataset, a recipient, a recurring job.</param>
/// <param name="RecurringJobId">The recurring job that started it.</param>
/// <param name="Queue">The queue it was last put on.</param>
/// <param name="StateAt">When it entered its state.</param>
/// <param name="DurationSeconds">How long its last run took, once ended.</param>
/// <param name="Error">Why it failed, without server paths.</param>
/// <param name="Actions">What an administrator may do with it: <c>requeue</c>, <c>delete</c>.</param>
public sealed record SystemJobDto(
    string JobId,
    string State,
    string Type,
    string Name,
    string? Parameter,
    string? RecurringJobId,
    string? Queue,
    DateTime? StateAt,
    double? DurationSeconds,
    string? Error,
    IReadOnlyList<string> Actions);

/// <summary>How long the job storage keeps the jobs that ended; null: until someone removes them.</summary>
public sealed record JobRetentionDto(double? SucceededSeconds, double? FailedSeconds);

/// <summary>One read of the system jobs of a state.</summary>
/// <param name="Items">The jobs, the newest state change first.</param>
/// <param name="Next">The <c>from</c> of the next read; null at the end.</param>
/// <param name="Scanned">How many jobs of the state this read looked at, tasks included.</param>
/// <param name="Retention">How long the storage keeps ended jobs.</param>
public sealed record SystemJobPageDto(
    IReadOnlyList<SystemJobDto> Items,
    int? Next,
    int Scanned,
    JobRetentionDto Retention);

/// <summary>Everything about one job, task or system job.</summary>
/// <param name="JobId">The id.</param>
/// <param name="Kind"><c>task</c> or <c>system</c>.</param>
/// <param name="State">The state.</param>
/// <param name="Name">The tool of a task, what a system job does.</param>
/// <param name="Task">The row of the admin task list, for a task that has one.</param>
/// <param name="System">The system job, for a system job.</param>
/// <param name="Timeline">The states the job went through, the oldest first.</param>
/// <param name="TimelineSource">
/// <c>history</c>: from the job storage. <c>index</c>: from the task history, whose states are <c>Created</c>,
/// <c>Waited</c>, <c>Processing</c> and the end.
/// </param>
/// <param name="Error">Why it failed or waits for a retry.</param>
/// <param name="Parameters">What it was started with.</param>
/// <param name="Relations">Its parent, its children and the other jobs of its workflow, 50 at most.</param>
/// <param name="Run">How it ran.</param>
/// <param name="Console">The lines a system job wrote, the newest 2000.</param>
/// <param name="InHangfire">Whether the job storage still has the job.</param>
public sealed record JobDetailDto(
    string JobId,
    string Kind,
    string State,
    string Name,
    AdminTaskSummaryDto? Task,
    SystemJobDto? System,
    IReadOnlyList<JobTimelineStepDto> Timeline,
    string TimelineSource,
    JobErrorDto? Error,
    IReadOnlyList<JobParameterDto> Parameters,
    IReadOnlyList<JobRelationDto> Relations,
    JobRunDto Run,
    IReadOnlyList<JobConsoleLineDto>? Console,
    bool InHangfire);

/// <summary>A state a job entered, and how long it stayed; the last one has no duration.</summary>
public sealed record JobTimelineStepDto(string State, DateTime At, double? DurationSeconds);

/// <summary>Why a job failed: the message without server paths, the exception type and, for the technical details, its stack.</summary>
public sealed record JobErrorDto(string? Message, string? Type, string? Details);

/// <summary>One parameter of a job.</summary>
public sealed record JobParameterDto(string Label, string? Value, JobLinkDto? Link);

/// <summary>What a parameter points to: <c>dataset</c>, <c>entry</c>, <c>user</c> or <c>recurring</c>.</summary>
public sealed record JobLinkDto(
    string Kind,
    string? OrgSlug,
    string? DsSlug,
    string? Path,
    string? UserId,
    string? RecurringJobId);

/// <summary>A task related to the job: <c>parent</c>, <c>child</c> or <c>sibling</c> of its workflow.</summary>
public sealed record JobRelationDto(
    string Relation,
    string JobId,
    string ToolId,
    string State,
    string? Target,
    string OrgSlug,
    string DsSlug);

/// <summary>How a job ran. <c>ToolRunP95</c> is the run time, in seconds, that 95 % of the runs of its tool stay under.</summary>
public sealed record JobRunDto(string? ServerId, int? AttemptCount, string? RequestHash, double? ToolRunP95);

/// <summary>One line of the console of a job.</summary>
public sealed record JobConsoleLineDto(DateTime At, string Text);
