using System;
using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>
/// The live picture of the jobs: what the servers, the queues and the running jobs look like at
/// <paramref name="ComputedAt"/>, and what is wrong with them. Times are UTC, durations seconds.
/// </summary>
/// <param name="ComputedAt">When the picture was read.</param>
/// <param name="IntervalSeconds">How often it is read while someone watches.</param>
/// <param name="Counts">The totals.</param>
/// <param name="OldestWait">The queue whose oldest job has waited the longest, the background rebuilds left out.</param>
/// <param name="Queues">The queues. Two queues served by the same workers both count them: the rows are never added up.</param>
/// <param name="WaitingLines">The tasks that wait for something else than a worker.</param>
/// <param name="Servers">The job servers.</param>
/// <param name="Running">The running jobs, the longest run first, 50 at most.</param>
/// <param name="RunningTotal">How many jobs run.</param>
/// <param name="Problems">What the health rules report.</param>
public sealed record JobsSnapshotDto(
    DateTime ComputedAt,
    int IntervalSeconds,
    JobCountsDto Counts,
    JobOldestWaitDto? OldestWait,
    IReadOnlyList<JobQueueStateDto> Queues,
    IReadOnlyList<JobWaitingLineDto> WaitingLines,
    IReadOnlyList<JobServerDto> Servers,
    IReadOnlyList<RunningJobDto> Running,
    int RunningTotal,
    IReadOnlyList<JobProblemDto> Problems);

/// <summary>The totals of the live picture. The busy and total workers are the sums over the servers.</summary>
public sealed record JobCountsDto(
    int BusyWorkers,
    int TotalWorkers,
    long Enqueued,
    int WaitingForSlot,
    int WaitingForNode,
    int Scheduled,
    int Indexing,
    int SucceededLastHour,
    int FailedLastHour);

/// <summary>A queue and how long its oldest job has waited for a worker.</summary>
public sealed record JobOldestWaitDto(string Queue, double Seconds);

/// <summary>One queue: the workers that serve it and the jobs that wait for one.</summary>
public sealed record JobQueueStateDto(
    string Name,
    int BusyWorkers,
    int TotalWorkers,
    long Enqueued,
    double? LatencySeconds);

/// <summary>The tasks that wait for one reason: <c>slot</c>, <c>node</c>, <c>scheduled</c> or <c>indexing</c>.</summary>
public sealed record JobWaitingLineDto(string Kind, int Count, double? OldestSeconds);

/// <summary>One job server. <c>Running</c> names the jobs its workers run.</summary>
public sealed record JobServerDto(
    string Id,
    string Machine,
    string Kind,
    IReadOnlyList<string> Queues,
    int WorkerCount,
    DateTime? StartedAt,
    DateTime? HeartbeatAt,
    IReadOnlyList<string> Running);

/// <summary>One running job: a task (<c>kind</c> <c>task</c>) or a system job (<c>system</c>).</summary>
public sealed record RunningJobDto
{
    public required string JobId { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public string? ToolId { get; init; }
    public string? OrgSlug { get; init; }
    public string? DsSlug { get; init; }
    public string? Target { get; init; }
    public string? UserId { get; init; }
    public string? Queue { get; init; }
    public string? ServerId { get; init; }
    public DateTime? StartedAt { get; init; }
    public int? ProgressPercent { get; init; }
    public string? PhaseMessage { get; init; }
    public bool WaitingForNode { get; init; }
    public string? RecurringJobId { get; init; }
    public bool LongRunning { get; init; }
}

/// <summary>
/// One problem of the job system. <c>Value</c> and <c>Limit</c> are seconds, or a fraction from 0 to 1 for a rate, the
/// ids of a table and the space of a disk.
/// </summary>
/// <param name="Rule">What is wrong.</param>
/// <param name="Level"><c>warning</c> or <c>failure</c>.</param>
/// <param name="Subject">What it is wrong with: a queue, a server, a job, a table, a storage folder.</param>
/// <param name="Value">What was measured.</param>
/// <param name="Limit">What it was measured against.</param>
/// <param name="JobId">The job, for a problem of one job.</param>
/// <param name="Detail">The error, for a problem of a recurring job.</param>
public sealed record JobProblemDto(
    string Rule,
    string Level,
    string Subject,
    double? Value = null,
    double? Limit = null,
    string? JobId = null,
    string? Detail = null);
