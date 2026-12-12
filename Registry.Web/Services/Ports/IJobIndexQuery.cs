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
    Task<long> CountGlobalAsync(string? toolId, string? state, string? userId, CancellationToken ct = default);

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

/// <summary>
/// Global task filter for the admin dashboard. Unlike <see cref="JobIndexQueryFilter"/>
/// it is not scoped to a single org/dataset; all filters are optional. The order is the whitelisted
/// <see cref="SortField"/> in the <see cref="SortOrder"/> direction, then by creation time (newest first), then by
/// job id, so a page is the same on every request.
/// </summary>
public sealed record JobIndexGlobalQueryFilter(
    string? ToolId = null,
    string? State = null,
    string? UserId = null,
    int Skip = 0,
    int Take = 50,
    JobIndexSortField SortField = JobIndexSortField.CreatedAt,
    JobIndexSortOrder SortOrder = JobIndexSortOrder.Descending);

/// <summary>
/// The tasks of one user that a submit deduplication may reuse (FR-RAS-11): the task of a tool that needs only read access
/// is authorized per user, so one user's task is never handed to another. A null <see cref="UserId"/> is the tasks of no
/// user (anonymous), which every caller of the dataset may already touch.
/// </summary>
/// <param name="UserId">The user (null: anonymous).</param>
public sealed record TaskOwnerScope(string? UserId);
