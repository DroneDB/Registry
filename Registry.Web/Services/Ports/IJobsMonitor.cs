using System;
using System.Collections.Generic;
using Hangfire.Common;

namespace Registry.Web.Services.Ports;

/// <summary>
/// What the job store (Hangfire) knows about the servers, queues and jobs of every host that shares it. Hangfire facts
/// only: what a job means for the Registry (its task, its dataset) is not known here. All times are UTC.
/// </summary>
public interface IJobsMonitor
{
    /// <summary>The servers the store lists by heartbeat.</summary>
    IReadOnlyList<JobServerFacts> Servers();

    /// <summary>Every job in Processing, with its server and its start.</summary>
    IReadOnlyList<MonitoredJob> Processing();

    /// <summary>
    /// The queues that have jobs waiting for a worker: how many, and since when the oldest one is enqueued. A job that a
    /// worker took, or that left the Enqueued state while its queue entry is still there, does not count.
    /// </summary>
    IReadOnlyList<QueueFacts> Queues();

    /// <summary>
    /// The number of jobs in each of <paramref name="states"/> (in every state when none is given); a state with no job
    /// is left out. The InMemory storage can not count the states of the application (Indexing, Waiting).
    /// </summary>
    IReadOnlyDictionary<string, long> StateCounts(params string[] states);

    /// <summary>What the store keeps of the recurring jobs <paramref name="ids"/>, one item per id, in their order.</summary>
    IReadOnlyList<RecurringFacts> Recurring(IReadOnlyCollection<string> ids);

    /// <summary>
    /// The jobs in <paramref name="state"/>, the newest state change first: at most <paramref name="count"/>
    /// (<see cref="MaxJobsPerRead"/> at most), after the first <paramref name="from"/>.
    /// </summary>
    IReadOnlyList<MonitoredJob> JobsInState(string state, int from, int count);

    /// <summary>Everything the store has about one job, or null when it does not have the job.</summary>
    JobRecord? Job(string jobId);

    /// <summary>
    /// The newest lines the runs of <paramref name="job"/> wrote to their console, at most <paramref name="count"/>, the
    /// oldest first. Apart from <see cref="Job"/>, because a console can be long and few readers show it.
    /// </summary>
    IReadOnlyList<ConsoleEntry> Console(JobRecord job, int count);

    /// <summary>How long the store keeps the jobs that ended.</summary>
    JobRetention Retention();

    /// <summary>The ids used by each table of the store that numbers its rows (MySQL storage only).</summary>
    IReadOnlyList<TableIdHeadroom> IdHeadroom();

    /// <summary>The most jobs one <see cref="JobsInState"/> read returns.</summary>
    const int MaxJobsPerRead = 500;
}

/// <summary>One job server.</summary>
/// <param name="Name">The name a Processing state gives as its server.</param>
/// <param name="Machine">The host the server runs on.</param>
/// <param name="Kind">The role of the server on its host (builds, rebuilds, jobs); empty when its name has none.</param>
public sealed record JobServerFacts(string Name, string Machine, string Kind, IReadOnlyList<string> Queues, int Workers,
    DateTime? StartedAt, DateTime? HeartbeatAt);

/// <summary>One job as the store keeps it now.</summary>
/// <param name="Job">The type, method and arguments; null when this process can not load them.</param>
/// <param name="Method">The "Type.Method" text of the job, known also when <paramref name="Job"/> is null.</param>
/// <param name="StateAt">When the job entered <paramref name="State"/>.</param>
/// <param name="Reason">The reason the store gives for the state.</param>
/// <param name="Queue">The queue the job was last enqueued on.</param>
/// <param name="ServerId">The server of the last run.</param>
/// <param name="StartedAt">The start of the last run.</param>
/// <param name="Duration">How long the last run took, for a job that succeeded or failed.</param>
/// <param name="Error">Why the job failed, or why it waits for a retry.</param>
public sealed record MonitoredJob(string Id, Job? Job, string Method, string State, DateTime? StateAt, string? Reason,
    string? Queue, string? RecurringJobId, string? ServerId, DateTime? StartedAt, TimeSpan? Duration, string? Error);

/// <summary>The jobs of a queue that wait for a worker.</summary>
public sealed record QueueFacts(string Queue, long Enqueued, DateTime? OldestEnqueuedAt);

/// <summary>How the last run of a recurring job went.</summary>
public enum RecurringRunOutcome
{
    Never,
    Queued,
    Running,
    Done,
    Failed,
    RetryScheduled,

    /// <summary>The run was deleted: another run was still in progress, or a person deleted it.</summary>
    Skipped,

    /// <summary>The store no longer has the run.</summary>
    Expired
}

/// <summary>What the store keeps of one recurring job.</summary>
/// <param name="Cron">Null when the store has no such recurring job.</param>
/// <param name="NextRun">Null when the job is not scheduled.</param>
/// <param name="ScheduleError">Why the store could not schedule the job.</param>
/// <param name="RetryAttempt">The attempts of the store to schedule the job after such an error.</param>
public sealed record RecurringFacts(string Id, string? Cron, DateTime? NextRun, DateTime? LastRun, string? LastJobId,
    RecurringRunOutcome Outcome, TimeSpan? Duration, string? Error, string? ScheduleError, int RetryAttempt);

/// <summary>Who a job belongs to, as its job parameters say.</summary>
public sealed record JobOrigin(string? OrgSlug = null, string? DsSlug = null, string? UserId = null,
    string? RecurringJobId = null);

/// <summary>Everything the store has about one job.</summary>
/// <param name="History">The states of the job, the oldest first.</param>
/// <param name="Failure">The last failure of a job that is failed or waits for a retry.</param>
/// <param name="RawArguments">The stored arguments of a job this process can not load.</param>
/// <param name="RunStarts">When each of its runs started, the oldest first.</param>
public sealed record JobRecord(MonitoredJob Summary, DateTime? CreatedAt, DateTime? ExpireAt, JobOrigin Origin,
    IReadOnlyList<JobStateEntry> History, JobFailure? Failure, string? RawArguments, IReadOnlyList<DateTime> RunStarts);

/// <summary>One state a job went through.</summary>
public sealed record JobStateEntry(string State, DateTime At, string? Reason);

/// <summary>The exception of a failed run.</summary>
public sealed record JobFailure(string? Type, string? Message, string? StackTrace);

/// <summary>One line of the console of a job.</summary>
public sealed record ConsoleEntry(DateTime At, string Text);

/// <summary>How long the store keeps a job that succeeded or failed; null: until someone removes it.</summary>
public sealed record JobRetention(TimeSpan? Succeeded, TimeSpan? Failed);

/// <summary>The ids of one table: the next one it gives out and the largest its id column holds.</summary>
public sealed record TableIdHeadroom(string Table, ulong NextId, ulong MaxId);
