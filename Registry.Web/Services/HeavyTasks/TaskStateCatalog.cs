using System;

namespace Registry.Web.Services.HeavyTasks;

/// <summary>
/// Canonical, server-authoritative catalog of Processing Platform task states.
/// Single source of truth shared by the task substrate (active/terminal
/// classification in the query layer and controller) and surfaced to clients via
/// the features payload, so the UI no longer hardcodes the state machine.
/// </summary>
public static class TaskStateCatalog
{
    /// <summary>
    /// Non-terminal states a task can be in until it ends. "Indexing" is the initial state of an indexed job until
    /// its publication completes, "Waiting" the state of a task of a user who already has the most tasks the server
    /// runs at once, until another of them ends (WaitingState.StateName; both kept as literals so this catalog does
    /// not depend on the Hangfire adapters).
    /// </summary>
    public static readonly string[] Active = ["Created", "Indexing", "Waiting", "Enqueued", "Scheduled", "Processing"];

    /// <summary>The state of a task that waits for a slot of its user (<see cref="Slot"/> holds the others).</summary>
    public const string Waiting = "Waiting";

    /// <summary>
    /// The active states in which a task occupies one of the slots of its user (<c>MaxConcurrentTasksPerUser</c>): every
    /// active state but <see cref="Waiting"/>. A task that has been published (Enqueued, Scheduled) or is being
    /// (Created, Indexing) is counted, so that the tasks a user submits at once never take more slots than there are.
    /// </summary>
    public static readonly string[] Slot = ["Created", "Indexing", "Enqueued", "Scheduled", "Processing"];

    /// <summary>Terminal states a task ends in.</summary>
    public static readonly string[] Terminal = ["Succeeded", "Failed", "Deleted"];

    /// <summary>All states in lifecycle order (active first, then terminal).</summary>
    public static readonly string[] All =
        ["Created", "Indexing", "Waiting", "Enqueued", "Scheduled", "Processing", "Succeeded", "Failed", "Deleted"];

    public static bool IsTerminal(string state) => Array.IndexOf(Terminal, state) >= 0;
}
