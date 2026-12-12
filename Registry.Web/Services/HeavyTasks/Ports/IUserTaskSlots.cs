using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;

namespace Registry.Web.Services.HeavyTasks.Ports;

/// <summary>
/// The slots of a user: at most <c>MaxConcurrentTasksPerUser</c> of the tasks of one user occupy one at a time
/// (<see cref="TaskStateCatalog.Slot"/>); a task submitted when they are all taken waits (<c>WaitingState</c>) and starts
/// when another task of the user leaves its slot. Every move into a slot state and every start of a waiting task runs
/// under one lock of the user and counts the slots from the job index, so concurrent submits and ends never take more
/// slots than there are, and the start of the waiting tasks is caused by the end of a task alone: no timer, no polling.
/// Whoever holds the lock of a user ends by starting the waiting tasks into the slots that are free, so a release that
/// gave up waiting for the lock is made by the holder that kept it waiting: the end it reports was written to the job
/// index before it began to wait, so that holder's last read sees the slot.
/// </summary>
public interface IUserTaskSlots
{
    /// <summary>
    /// Moves the job <paramref name="jobId"/> of <paramref name="userId"/> from <paramref name="expectedState"/> to
    /// <paramref name="destination"/> when the user has a free slot, to <c>Waiting</c> when it has none. The move is
    /// the expected-state change of the job store, so a job that left <paramref name="expectedState"/> meanwhile
    /// (cancelled, published by another host) is not touched.
    /// </summary>
    /// <returns>True when the job was moved (to either state); false when it was no longer in <paramref name="expectedState"/>.</returns>
    /// <exception cref="Exceptions.TransientException">Another holder kept the lock of the user for longer than the wait.</exception>
    Task<bool> AdmitAsync(string jobId, string userId, string expectedState, IState destination,
        CancellationToken ct = default);

    /// <summary>
    /// Starts the oldest waiting tasks of <paramref name="userId"/> while it has free slots: call it after a task of
    /// the user left its slot state in the job index. Each start is the expected-state change of the job store from
    /// <c>Waiting</c> to <c>Enqueued</c>, so a waiting task that was cancelled meanwhile is skipped and none starts twice.
    /// </summary>
    /// <exception cref="Exceptions.TransientException">Another holder kept the lock of the user for longer than the wait.</exception>
    Task ReleaseAsync(string userId, CancellationToken ct = default);

    /// <summary>
    /// Runs the failed job <paramref name="jobId"/> again: the task of a user is admitted as a new one is
    /// (<see cref="AdmitAsync"/> from <c>Failed</c>: it waits when the user has no free slot), any other job is simply
    /// queued again.
    /// </summary>
    /// <returns>True when the job was moved; false when it was no longer in <c>Failed</c>.</returns>
    /// <exception cref="Exceptions.TransientException">Another holder kept the lock of the user for longer than the wait.</exception>
    Task<bool> RequeueAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// <see cref="ReleaseAsync"/> for the user of the task <paramref name="jobId"/> that has just left its slot, read
    /// from the job index; nothing for a task that counts toward no user's limit (a build, a job of the system).
    /// </summary>
    Task ReleaseForTaskAsync(string jobId, CancellationToken ct = default);
}
