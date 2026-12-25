using System;
using System.Collections.Generic;
using Registry.Web.Utilities;

namespace Registry.Web.Models.DTO;

/// <summary>One recurring job of the Registry and how its last run went.</summary>
/// <param name="Id">The Hangfire id of the recurring job.</param>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it does, in one line.</param>
/// <param name="Cron">Its schedule; null when it is not scheduled.</param>
/// <param name="Setting">The setting of its schedule; null when the schedule is fixed.</param>
/// <param name="NextRun">When it runs next.</param>
/// <param name="Status"><c>enabled</c>, <c>disabled</c> or <c>not-scheduled</c>.</param>
/// <param name="Outcome">
/// Of the last run: <c>never</c>, <c>queued</c>, <c>running</c>, <c>done</c>, <c>failed</c>, <c>retry-scheduled</c>,
/// <c>skipped</c> (another run was in progress, or someone deleted it) or <c>expired</c> (the storage no longer has it).
/// </param>
/// <param name="LastRun">When the last run was started.</param>
/// <param name="LastJobId">The job of the last run.</param>
/// <param name="DurationSeconds">How long the last run took, once ended.</param>
/// <param name="Error">Why it failed, without server paths.</param>
/// <param name="ScheduleError">Why it could not be scheduled, without server paths.</param>
public sealed record RecurringJobDto(
    string Id,
    string Name,
    string Description,
    string? Cron,
    string? Setting,
    DateTime? NextRun,
    string Status,
    string Outcome,
    DateTime? LastRun,
    string? LastJobId,
    double? DurationSeconds,
    string? Error,
    string? ScheduleError);

/// <summary>What the live picture does not hold about the queues: the use of the task slots and the figures per queue.</summary>
public sealed record JobQueuesDto(IReadOnlyList<JobSlotDto> Slots, IReadOnlyList<QueueMetricsDto> Queues);

/// <summary>
/// The use of one task limit, as it is enforced: the tasks of a user that wait do not take a slot and are counted apart;
/// those of an organization and of the server count. Builds are no tasks here.
/// </summary>
/// <param name="Scope"><c>user</c>, <c>organization</c> or <c>server</c>.</param>
/// <param name="Id">The user id or the organization slug; null for the server.</param>
/// <param name="Name">The user name or the organization name.</param>
/// <param name="Used">The tasks that count toward the limit.</param>
/// <param name="Limit">The limit.</param>
/// <param name="Waiting">The tasks that wait for a slot.</param>
public sealed record JobSlotDto(string Scope, string? Id, string? Name, int Used, int Limit, int Waiting);

/// <summary>The hosts and processing nodes that run jobs.</summary>
/// <param name="Machine">The host that answers.</param>
/// <param name="Budget">Its processing budget; null when it runs no jobs.</param>
/// <param name="Hosts">What each job host reports about itself.</param>
/// <param name="Nodes">The NodeODX processing nodes.</param>
public sealed record JobServersDto(
    string Machine,
    ProcessingBudgetDto? Budget,
    IReadOnlyList<JobHostDto> Hosts,
    IReadOnlyList<JobNodeDto> Nodes);

/// <summary>The concurrency and the resources of a build on a job host.</summary>
public sealed record ProcessingBudgetDto(
    int HeavyWorkers,
    int LightWorkers,
    int BuildThreads,
    int BackgroundRebuildThreads,
    int BuildCacheMb,
    int BuildWarpMemoryMb)
{
    /// <summary>The budget of a job host; null for a host that has none.</summary>
    public static ProcessingBudgetDto? Of(ProcessingBudget? budget) => budget == null
        ? null
        : new ProcessingBudgetDto(budget.HeavyWorkers, budget.LightWorkers, budget.BuildThreads,
            budget.BackgroundRebuildThreads, budget.BuildCacheMb, budget.BuildWarpMemoryMb);
}

/// <summary>One job host, as it reports itself.</summary>
public sealed record JobHostDto(
    string Machine,
    string Role,
    string Version,
    DateTime StartedAt,
    DateTime UpdatedAt,
    bool Lost,
    ProcessingBudgetDto? Budget,
    double? CpuPercent,
    long? MemoryUsedBytes,
    long? MemoryTotalBytes,
    double? Load1,
    int Cores,
    IReadOnlyList<JobHostDiskDto> Disks);

/// <summary>A storage folder of a job host.</summary>
public sealed record JobHostDiskDto(string Name, long FreeBytes, long TotalBytes);

/// <summary>
/// One NodeODX processing node. The status is read from the nodes the operator configured; it is null for a node that
/// needs the token of a user.
/// </summary>
/// <param name="Id">The id of the node.</param>
/// <param name="Title">Its title.</param>
/// <param name="Source"><c>config</c>, <c>shared</c> or <c>org</c>.</param>
/// <param name="Reachable">Whether it answered.</param>
/// <param name="Version">Its version.</param>
/// <param name="TaskQueueCount">The tasks in its own queue.</param>
/// <param name="MaxParallelTasks">The tasks it runs at once.</param>
/// <param name="Error">Why it did not answer.</param>
/// <param name="Waiting">The tasks of the Registry that wait for the node to start them.</param>
/// <param name="Running">The tasks of the Registry that the node runs.</param>
public sealed record JobNodeDto(
    string Id,
    string Title,
    string Source,
    bool? Reachable,
    string? Version,
    int? TaskQueueCount,
    int? MaxParallelTasks,
    string? Error,
    int Waiting,
    int Running);
