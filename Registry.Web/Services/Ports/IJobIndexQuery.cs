using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Data.Models;

namespace Registry.Web.Services.Ports;

/// <summary>
/// JobIndex query interface for Hangfire job tracking (list, filter, count).
/// </summary>
public interface IJobIndexQuery
{
    Task<JobIndex[]> GetByOrgDsAsync(string orgSlug, string dsSlug, int skip = 0, int take = 200, CancellationToken ct = default);

    /// <summary>Single task lookup scoped to its dataset, for per-task status/ownership checks.</summary>
    Task<JobIndex?> GetByJobIdAsync(string orgSlug, string dsSlug, string jobId, CancellationToken ct = default);

    /// <summary>
    /// The given paths that have a not-yet-finished job of <paramref name="toolId"/>.
    /// Reads only the active rows of those paths.
    /// </summary>
    Task<HashSet<string>> GetActivePathsAsync(string orgSlug, string dsSlug, string toolId,
        IReadOnlyCollection<string> paths, CancellationToken ct = default);

    /// <summary>
    /// The not-yet-finished jobs of <paramref name="toolId"/> of the given paths (a path may have several), with
    /// what tells a waiting background rebuild from a running build. Reads only the active rows of those paths.
    /// </summary>
    Task<IReadOnlyList<ActiveJob>> GetActiveJobsAsync(string orgSlug, string dsSlug, string toolId,
        IReadOnlyCollection<string> paths, CancellationToken ct = default);

    /// <summary>
    /// The not-yet-finished jobs of <paramref name="toolId"/> of the files directly in the given folders ("" is the root
    /// of the dataset; not the folders under them), as <see cref="GetActiveJobsAsync"/> gives them: the jobs of a listed
    /// file and of the files beside it, whatever their names. One read of the active rows of the dataset and tool (an
    /// index range: the jobs that run or wait, never the history). Paths compare as libddb names them, letter case
    /// included.
    /// </summary>
    Task<IReadOnlyList<ActiveJob>> GetActiveJobsInFoldersAsync(string orgSlug, string dsSlug, string toolId,
        IReadOnlyCollection<string> folders, CancellationToken ct = default);

    /// <summary>
    /// The not-yet-finished jobs of <paramref name="toolId"/> of the given paths and of every path under them (the
    /// files of a folder), each once. Paths compare as libddb names them, letter case included.
    /// </summary>
    Task<JobIndex[]> GetActiveUnderAsync(string orgSlug, string dsSlug, string toolId,
        IReadOnlyCollection<string> paths, CancellationToken ct = default);

    /// <summary>
    /// The most recent <paramref name="toolId"/> job of each given path that has one: its id, state and method text.
    /// Reads only those columns of the jobs of those paths, never the whole dataset history.
    /// </summary>
    Task<IReadOnlyDictionary<string, LatestJob>> GetLatestJobsByPathAsync(string orgSlug, string dsSlug, string toolId,
        IReadOnlyCollection<string> paths, CancellationToken ct = default);

    /// <summary>
    /// Whether <paramref name="path"/> has more than one succeeded job of <paramref name="toolId"/>: a build of it
    /// ended before the one that just did. The database compares the path (MariaDB ignores its case), so the answer
    /// may be true for a path that differs by case only: it says whether to look, not what to remove.
    /// </summary>
    Task<bool> HasSeveralSucceededJobsAsync(string orgSlug, string dsSlug, string toolId, string path,
        CancellationToken ct = default);

    Task<JobIndex[]> GetByStateAsync(string state, int skip = 0, int take = 1000, CancellationToken ct = default);

    /// <summary>Flexible TaskHistory query filtered by tool/state/path/user/workflow.</summary>
    Task<JobIndex[]> QueryAsync(JobIndexQueryFilter filter, CancellationToken ct = default);

    /// <summary>
    /// Global (cross org/dataset) task query for the admin dashboard.
    /// Filtered by tool/state/user with server-side paging, ordered by the whitelisted field and direction of the
    /// filter (creation, newest first, by default) with a deterministic tie-break.
    /// </summary>
    Task<JobIndex[]> QueryGlobalAsync(JobIndexGlobalQueryFilter filter, CancellationToken ct = default);

    /// <summary>Counts all tasks matching the global filter, for paging totals.</summary>
    Task<long> CountGlobalAsync(JobTaskFilter filter, CancellationToken ct = default);

    /// <summary>
    /// The tasks of every dataset that succeeded or failed in <paramref name="window"/> (the same rule as
    /// <see cref="JobTaskFilter.Finished"/>), with what the metrics read of them.
    /// </summary>
    Task<EndedTask[]> GetFinishedAsync(TimeWindow window, CancellationToken ct = default);

    /// <summary>
    /// The tasks of every dataset that failed in <paramref name="window"/> and are still failed, with what tells what
    /// went wrong. Of each error message, the first <paramref name="messageLength"/> characters.
    /// </summary>
    Task<FailedTask[]> GetFailedAsync(TimeWindow window, int messageLength, CancellationToken ct = default);

    /// <summary>The runs of the tasks of every dataset that succeeded in <paramref name="window"/> and started.</summary>
    Task<SucceededRun[]> GetSucceededRunsAsync(TimeWindow window, CancellationToken ct = default);

    /// <summary>How many tasks were created in <paramref name="window"/>, per organization and user.</summary>
    Task<CreatedTasks[]> CountCreatedAsync(TimeWindow window, CancellationToken ct = default);

    /// <summary>The tasks among <paramref name="jobIds"/>, with what the live picture shows of a running one.</summary>
    Task<LiveTask[]> GetLiveTasksAsync(IReadOnlyCollection<string> jobIds, CancellationToken ct = default);

    /// <summary>
    /// How many tasks are in each of <paramref name="states"/> and since when the oldest one is; a state with no task is
    /// left out. Meant for the states a task passes through, never for the ended ones.
    /// </summary>
    Task<PendingTasks[]> CountPendingAsync(IReadOnlyCollection<string> states, CancellationToken ct = default);

    /// <summary>How many tasks succeeded and failed in <paramref name="window"/>, in one read.</summary>
    Task<EndedCounts> CountEndedAsync(TimeWindow window, CancellationToken ct = default);

    /// <summary>
    /// The unfinished tasks that count toward the task limits (<see cref="HeavyTasks.UserTasks.CountTowardLimits"/>), per
    /// organization and user, the ones that wait for a slot apart.
    /// </summary>
    Task<SlotUse[]> CountSlotUseAsync(CancellationToken ct = default);

    /// <summary>The running tasks of each processing node, the ones that wait for the node apart.</summary>
    Task<NodeTasks[]> CountNodeTasksAsync(CancellationToken ct = default);

    /// <summary>Which of <paramref name="jobIds"/> are tasks.</summary>
    Task<IReadOnlySet<string>> GetExistingAsync(IReadOnlyCollection<string> jobIds, CancellationToken ct = default);

    /// <summary>What the detail of a job and the actions on it read of its task, or null when the job is no task.</summary>
    Task<TaskFacts?> GetFactsAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// The parent of a task, its children and the other tasks of its workflow, in that order, each once and at most
    /// <paramref name="take"/> in all.
    /// </summary>
    Task<IReadOnlyList<RelatedTask>> GetRelatedAsync(TaskFacts task, int take, CancellationToken ct = default);

    /// <summary>
    /// Finds an existing active or recently-succeeded task with the same dedup hash,
    /// for submit deduplication. With <paramref name="ownedBy"/>, only a task of that user.
    /// </summary>
    Task<JobIndex?> FindDedupCandidateAsync(
        string orgSlug, string dsSlug, string toolId, string requestHash,
        int lookbackHours, TaskOwnerScope? ownedBy = null, CancellationToken ct = default);

    /// <summary>
    /// Finds an unfinished task (<c>Indexing</c> included) with the same dedup hash, never a finished one: the
    /// submit deduplication of a tool that writes the dataset, whose earlier result may since have been deleted
    /// or replaced (FR-PRC-02). With <paramref name="ownedBy"/>, only a task of that user.
    /// </summary>
    Task<JobIndex?> FindActiveDedupCandidateAsync(
        string orgSlug, string dsSlug, string toolId, string requestHash, TaskOwnerScope? ownedBy = null,
        CancellationToken ct = default);

    /// <summary>
    /// Counts the active tasks of users (<see cref="HeavyTasks.UserTasks.CountTowardLimits"/>: no builds, no
    /// jobs of the automatic build service or of no user), optionally scoped by org, user and/or tool.
    /// </summary>
    Task<long> CountActiveUserTasksAsync(string? orgSlug = null, string? userId = null,
        string? toolId = null, CancellationToken ct = default);

    /// <summary>
    /// Counts the active tasks of <paramref name="userId"/> (as <see cref="CountActiveUserTasksAsync"/> does) that run on a
    /// node users define (<see cref="Registry.Web.Models.NodeSources.UserDefined"/>: a shared-token node or an organization's
    /// node). The tasks on the nodes the operator configured, and those that recorded no node, are not counted.
    /// </summary>
    Task<long> CountActiveUserNodeTasksAsync(string userId, CancellationToken ct = default);

    /// <summary>
    /// What the slots of <paramref name="userId"/> hold, from one indexed read of the user's unfinished tasks
    /// (<see cref="HeavyTasks.UserTasks.CountTowardLimits"/>): how many of them are in a slot state
    /// (<see cref="HeavyTasks.TaskStateCatalog.Slot"/>) and which wait for one, the oldest waiting first. The task
    /// <paramref name="exceptJobId"/> is left out (the task whose own admission asks).
    /// </summary>
    Task<UserSlots> GetUserSlotsAsync(string userId, string? exceptJobId = null, CancellationToken ct = default);

    /// <summary>
    /// The user a task belongs to when it counts toward the task limits whatever its state
    /// (<see cref="HeavyTasks.UserTasks.AreUserTasks"/>); null for a build, a job of the system or one the index does not have.
    /// </summary>
    Task<string?> GetUserOfTaskAsync(string jobId, CancellationToken ct = default);

    /// <summary>The users that have a task in the <c>Waiting</c> state (<see cref="HeavyTasks.UserTasks.CountTowardLimits"/>).</summary>
    Task<IReadOnlyList<string>> GetUsersWithWaitingTasksAsync(CancellationToken ct = default);

    /// <summary>
    /// The tasks of users (<see cref="HeavyTasks.UserTasks.AreUserTasks"/>) in one of <paramref name="states"/>, oldest
    /// first: a user has at most <c>MaxQueuedTasksPerUser</c> unfinished tasks, so the read of the rows that hold their
    /// slots is small.
    /// </summary>
    Task<JobIndex[]> GetUserTasksInStatesAsync(IReadOnlyCollection<string> states, CancellationToken ct = default);

    /// <summary>
    /// The output paths of the tasks of the dataset that have not finished (<see cref="HeavyTasks.TaskStateCatalog.Active"/>,
    /// including <c>Indexing</c>), from their <c>OutputPathsJson</c>. Reads only the active rows that declare outputs.
    /// </summary>
    Task<IReadOnlyList<ActiveTaskOutputs>> GetActiveOutputsAsync(string orgSlug, string dsSlug,
        CancellationToken ct = default);
}

/// <summary>A task that waits for a slot of its user: its job id and the queue it was submitted to (null: the default).</summary>
public readonly record struct WaitingTask(string JobId, string? Queue);

/// <summary>
/// The slots of one user: <paramref name="Occupied"/> of its tasks are in a slot state and <paramref name="Waiting"/>
/// wait for one, oldest first (the order they started waiting in).
/// </summary>
public sealed record UserSlots(int Occupied, IReadOnlyList<WaitingTask> Waiting);

/// <summary>The files an unfinished task writes: its id, its tool and its declared output paths.</summary>
public sealed record ActiveTaskOutputs(string JobId, string ToolId, IReadOnlyList<string> Paths);

/// <summary>The newest job of an entry: its Hangfire job id, its state in the index and the method text of its row.</summary>
public readonly record struct LatestJob(string JobId, string State, string? MethodDisplay);

/// <summary>A job of an entry that has not finished: its Hangfire state and the method text of its row.</summary>
public readonly record struct ActiveJob(string Path, string State, string? MethodDisplay);

public sealed record JobIndexQueryFilter(
    string OrgSlug, string DsSlug,
    string? ToolId = null, string? State = null, string? Path = null,
    string? UserId = null, string? WorkflowExecutionId = null, string? ParentJobId = null,
    int Skip = 0, int Take = 50);

/// <summary>The columns of the admin task list that the server can sort by (FR-PRC-28).</summary>
public enum JobIndexSortField
{
    /// <summary>The creation time of the task (wire name <c>createdAt</c>), the default.</summary>
    CreatedAt,
    /// <summary>The state of the task (wire name <c>state</c>).</summary>
    State,
    /// <summary>The tool of the task (wire name <c>toolId</c>).</summary>
    ToolId
}

/// <summary>The direction of the sort of the admin task list (wire names <c>asc</c>, <c>desc</c>).</summary>
public enum JobIndexSortOrder
{
    /// <summary>Smallest first.</summary>
    Ascending,
    /// <summary>Largest first, the default.</summary>
    Descending
}

/// <summary>The instants from <paramref name="From"/> (included) to <paramref name="Before"/> (excluded).</summary>
/// <param name="From">The first instant, UTC.</param>
/// <param name="Before">The first instant after the window, UTC; null for a window that reaches the present.</param>
public readonly record struct TimeWindow(DateTime From, DateTime? Before = null);

/// <summary>
/// The runs that are longer than usual for their tool: a task that runs since more than the seconds of its tool before
/// <paramref name="Now"/>, or that ended after a run longer than that. A tool that has no seconds here has no long run.
/// </summary>
/// <param name="Now">The present, UTC, which a running task is measured against.</param>
/// <param name="SecondsByTool">For each tool, the run time that is still usual.</param>
public sealed record SlowRuns(DateTime Now, IReadOnlyDictionary<string, double> SecondsByTool);

/// <summary>
/// Which tasks of every dataset the admin list shows and counts: every condition that is set applies.
/// </summary>
/// <param name="ToolId">Only the tasks of this tool.</param>
/// <param name="State">Only the tasks in this state, as the task lists name it.</param>
/// <param name="UserId">Only the tasks of this user.</param>
public sealed record JobTaskFilter(string? ToolId = null, string? State = null, string? UserId = null)
{
    /// <summary>Only the tasks that wait for a processing node to start them.</summary>
    public bool WaitingForNode { get; init; }

    /// <summary>Only the tasks whose row names this queue.</summary>
    public string? Queue { get; init; }

    /// <summary>Only the tasks of this organization.</summary>
    public string? OrgSlug { get; init; }

    /// <summary>Only the tasks of the datasets with this slug.</summary>
    public string? DsSlug { get; init; }

    /// <summary>Only the tasks submitted to this processing node.</summary>
    public string? NodeId { get; init; }

    /// <summary>Only the tasks created in this window.</summary>
    public TimeWindow? Created { get; init; }

    /// <summary>
    /// Only the tasks that succeeded or failed in this window: the time of the end that matches the present state. A
    /// deleted or cancelled task has none.
    /// </summary>
    public TimeWindow? Finished { get; init; }

    /// <summary>Only the runs that are longer than usual for their tool.</summary>
    public SlowRuns? Slow { get; init; }

    /// <summary>Only the tasks whose path, target label, dataset slug or error message contains this text, in any letter case.</summary>
    public string? Text { get; init; }

    /// <summary>Only the tasks with one of these ids.</summary>
    public IReadOnlyCollection<string>? Ids { get; init; }
}

/// <summary>
/// The page of the admin task list. Unlike <see cref="JobIndexQueryFilter"/> it is not scoped to a single org/dataset.
/// The order is the whitelisted <see cref="SortField"/> in the <see cref="SortOrder"/> direction, then by creation time
/// (newest first), then by job id, so a page is the same on every request.
/// </summary>
public sealed record JobIndexGlobalQueryFilter(
    JobTaskFilter? Where = null,
    int Skip = 0,
    int Take = 50,
    JobIndexSortField SortField = JobIndexSortField.CreatedAt,
    JobIndexSortOrder SortOrder = JobIndexSortOrder.Descending);

/// <summary>A task that succeeded or failed, as the metrics read it.</summary>
/// <param name="ToolId">The tool of the task.</param>
/// <param name="ToolVersion">The version of the tool.</param>
/// <param name="Succeeded">Whether it succeeded; otherwise it failed.</param>
/// <param name="Queue">The queue the row names.</param>
/// <param name="MethodDisplay">The method text of the row; read only when the queue may have to be derived from it.</param>
/// <param name="AttemptCount">How many times the task started; null when not known.</param>
/// <param name="CreatedAt">When the task was submitted.</param>
/// <param name="StartedAt">When its last attempt started; null when it never did.</param>
/// <param name="FinishedAt">When it reached its present state.</param>
public sealed record EndedTask(string ToolId, string ToolVersion, bool Succeeded, string? Queue, string? MethodDisplay,
    int? AttemptCount, DateTime CreatedAt, DateTime? StartedAt, DateTime FinishedAt);

/// <summary>A task that is failed, as the grouping of the failures reads it.</summary>
public sealed record FailedTask(string JobId, string ToolId, string? ErrorType, string? ErrorMessage, DateTime FailedAt,
    string OrgSlug);

/// <summary>The run of a task that succeeded: its tool and the start and end of its last attempt.</summary>
public readonly record struct SucceededRun(string ToolId, DateTime StartedAt, DateTime FinishedAt);

/// <summary>The number of tasks one user (null: none) created in one organization.</summary>
public sealed record CreatedTasks(string OrgSlug, string? UserId, int Count);

/// <summary>A running task, as the live picture of the jobs shows it.</summary>
/// <param name="StartedAt">
/// When its run started: when its node started it, for a task that waited for one, and the first start, for a run that
/// replaced a lost one.
/// </param>
public sealed record LiveTask(string JobId, string OrgSlug, string DsSlug, string ToolId, string? UserId, string? Queue,
    string? TargetLabel, string? Path, int? ProgressPercent, string? PhaseMessage, bool WaitingForNode,
    DateTime? StartedAt);

/// <summary>The tasks of one state: how many, and when the oldest one entered it.</summary>
public sealed record PendingTasks(string State, int Count, DateTime OldestSince);

/// <summary>How many tasks succeeded and failed in a window.</summary>
public readonly record struct EndedCounts(int Succeeded, int Failed);

/// <summary>The unfinished tasks of one user in one organization, either waiting for a slot or holding one.</summary>
public sealed record SlotUse(string OrgSlug, string UserId, bool Waiting, int Count);

/// <summary>The running tasks of one processing node, either waiting for it or run by it.</summary>
public sealed record NodeTasks(string NodeId, string? Source, string? Label, bool Waiting, int Count);

/// <summary>What the detail of a job reads of its task.</summary>
public sealed record TaskFacts(string JobId, string OrgSlug, string DsSlug, string State, string ToolId, string? ParentJobId,
    string? WorkflowExecutionId, string? RequestHash, int? AttemptCount, string? WorkerServerId, string? ErrorType,
    string? ErrorMessage, DateTime CreatedAt, DateTime? StartedAt, DateTime? SucceededAt, DateTime? FailedAt,
    DateTime? DeletedAt);

/// <summary>A task related to another: <c>parent</c>, <c>child</c> or <c>sibling</c>.</summary>
public sealed record RelatedTask(string Relation, string JobId, string ToolId, string State, string? Target,
    string OrgSlug, string DsSlug);

/// <summary>
/// The tasks of one user that a submit deduplication may reuse (FR-RAS-11): the task of a tool that needs only read access
/// is authorized per user, so one user's task is never handed to another. A null <see cref="UserId"/> is the tasks of no
/// user (anonymous), which every caller of the dataset may already touch.
/// </summary>
/// <param name="UserId">The user (null: anonymous).</param>
public sealed record TaskOwnerScope(string? UserId);
