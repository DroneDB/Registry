using System.Collections.Generic;
using Hangfire.States;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Ports;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>
/// What a task row offers its reader (D-024, FR-XC-15): the Registry decides it from the task's state
/// (<see cref="TaskStateCatalog"/>) and the caller's rights (<see cref="TaskAuthorizer"/>), and the task summaries carry
/// it as <c>actions</c>. The Hub renders these buttons and no others.
/// </summary>
public static class TaskActions
{
    public const string Cancel = "cancel";
    public const string Retry = "retry";
    public const string Delete = "delete";
    public const string ViewLog = "viewLog";

    /// <summary>
    /// The actions on a task in <paramref name="state"/>. A caller who may touch the task (its owner, the dataset's
    /// owner, an admin, or anybody for a system task) reads its log (D-033); with write access to the dataset too, it
    /// cancels an active task, retries a failed one (only a failed one, D-037: a cancelled task is started again from
    /// its tool) and deletes an ended one. A task that committed its result (FR-XC-27: its write record is committed)
    /// offers neither Cancel nor Retry: its cancel and its retry both answer 409 (Conflict), except the Retry of a failed
    /// task whose tool runs again after its commit (<see cref="MayRetry"/>). A reader without write
    /// access cancels the active tasks it started of a tool that needs only read access (a contour run, a raster export:
    /// NFR-001, FR-XC-15), and nothing else.
    /// </summary>
    /// <param name="state">The task's state.</param>
    /// <param name="mayTouch">The caller may touch the task (<see cref="TaskCaller.MayTouch"/>).</param>
    /// <param name="canWrite">The caller has write access to the task's dataset.</param>
    /// <param name="committed">The task committed its result (<see cref="TaskWriteRecord.IsCommitted"/>).</param>
    /// <param name="ownReadTask">The caller started the task, and its tool needs only read access
    /// (<see cref="TaskCaller.OwnsReadTask"/>).</param>
    /// <returns>The actions, in the order the row shows them.</returns>
    /// <param name="runsAgainAfterItsCommit">The tool of the task repeats its whole run after its commit
    /// (<see cref="IHeavyTool.RunsAgainAfterItsCommit"/>): a failed task of it is retried even when committed.</param>
    /// <param name="retryOfNode">The caller may retry the task as far as its node goes (<see cref="MayRetryOnNode"/>):
    /// false leaves Retry out of the actions of a failed task.</param>
    public static IReadOnlyList<string> For(string state, bool mayTouch, bool canWrite, bool committed = false,
        bool ownReadTask = false, bool runsAgainAfterItsCommit = false, bool retryOfNode = true)
    {
        if (!mayTouch)
            return [];
        if (!canWrite)
            return ownReadTask && !committed && !TaskStateCatalog.IsTerminal(state) ? [ViewLog, Cancel] : [ViewLog];

        if (TaskStateCatalog.IsTerminal(state))
            return state == FailedState.StateName && MayRetry(committed, runsAgainAfterItsCommit) && retryOfNode
                ? [ViewLog, Retry, Delete]
                : [ViewLog, Delete];

        return committed ? [ViewLog] : [ViewLog, Cancel];
    }

    /// <summary>
    /// Whether a failed task may run again as far as its commit goes: one that committed its result is not retried (its
    /// output is kept, its sources may be gone), unless its tool repeats its whole run after its commit (a rescan). The
    /// one rule of the Retry action and of the retry itself (<see cref="TaskRetry"/>).
    /// </summary>
    /// <param name="committed">The task committed its result (<see cref="TaskWriteRecord.IsCommitted"/>).</param>
    /// <param name="runsAgainAfterItsCommit">Its tool runs again after its commit
    /// (<see cref="IHeavyTool.RunsAgainAfterItsCommit"/>).</param>
    public static bool MayRetry(bool committed, bool runsAgainAfterItsCommit) => !committed || runsAgainAfterItsCommit;

    /// <summary>
    /// Whether the caller may retry the task as far as the node it ran on goes: a task on a shared-token node runs on the
    /// token of the user who started it, so only that user retries it; any other task is retried by whoever may retry it.
    /// The one rule of the Retry action and of the retry itself (<see cref="TaskRetry"/>).
    /// </summary>
    /// <param name="nodeSource">Where the node of the task comes from (<see cref="NodeSources"/>); null for a task without a node record.</param>
    /// <param name="taskUserId">The user the task belongs to (the one who started it).</param>
    /// <param name="callerId">The caller, null when anonymous.</param>
    public static bool MayRetryOnNode(string? nodeSource, string? taskUserId, string? callerId) =>
        nodeSource != NodeSources.Shared || (callerId is not null && callerId == taskUserId);
}

/// <summary>
/// Who reads a dataset's tasks: the user (null when anonymous), whether they own the dataset or are an admin, and
/// whether they may write to it, and the tools that need only read access (<see cref="TaskAuthorizer.ReadTools"/>). Asked
/// once per request (<see cref="TaskAuthorizer.CallerAsync"/>).
/// </summary>
/// <param name="UserId">The user, null when anonymous.</param>
/// <param name="OwnsDataset">The user owns the dataset or is an admin.</param>
/// <param name="CanWrite">The user may write to the dataset.</param>
/// <param name="ReadTools">The tools that need only read access (<see cref="TaskAuthorizer.ReadTools"/>).</param>
/// <param name="ToolsRunningAgainAfterCommit">The tools whose failed tasks are retried after their commit
/// (<see cref="TaskAuthorizer.ToolsRunningAgainAfterCommit"/>).</param>
public sealed record TaskCaller(string? UserId, bool OwnsDataset, bool CanWrite, IReadOnlySet<string>? ReadTools = null,
    IReadOnlySet<string>? ToolsRunningAgainAfterCommit = null)
{
    /// <summary>The ownership rule of
    /// <see cref="TaskAuthorizer.LoadAsync(string, string, string, Managers.AccessType, System.Threading.CancellationToken)"/>:
    /// a system task, the task's owner, the dataset's owner or an admin.</summary>
    /// <param name="taskUserId">The user the task belongs to (null: a system task).</param>
    public bool MayTouch(string? taskUserId) =>
        taskUserId is null || (UserId is not null && taskUserId == UserId) || OwnsDataset;

    /// <summary>The caller (signed in) started the task, of a tool that needs only read access: it may cancel it
    /// without write access to the dataset (NFR-001).</summary>
    /// <param name="taskUserId">The user the task belongs to (null: a system or an anonymous task).</param>
    /// <param name="toolId">The tool of the task.</param>
    public bool OwnsReadTask(string? taskUserId, string? toolId) =>
        UserId is not null && taskUserId == UserId && toolId is not null && ReadTools?.Contains(toolId) == true;

    /// <summary>The actions of a task (<see cref="TaskActions.For"/>).</summary>
    /// <param name="nodeSource">Where the node the task ran on comes from (<see cref="NodeSources"/>), null for a task without one.</param>
    public IReadOnlyList<string> ActionsOn(string state, string? taskUserId, bool committed = false,
        string? toolId = null, string? nodeSource = null) =>
        TaskActions.For(state, MayTouch(taskUserId), CanWrite, committed, OwnsReadTask(taskUserId, toolId),
            toolId is not null && ToolsRunningAgainAfterCommit?.Contains(toolId) == true,
            TaskActions.MayRetryOnNode(nodeSource, taskUserId, UserId));
}
