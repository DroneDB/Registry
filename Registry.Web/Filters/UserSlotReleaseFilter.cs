using System.Linq;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Ports;

namespace Registry.Web.Filters;

/// <summary>
/// Hangfire state filter that starts the waiting tasks of a user when one of its tasks ends (succeeded, failed or
/// cancelled out of a slot state): the end of the task is the only trigger of the start, on the host that applies the
/// state (<see cref="IUserTaskSlots.ReleaseForTaskAsync"/>). A failure of its work is logged and the state change goes
/// on (<see cref="StateFilterGuard"/>); the next task of the user to end, or the start of a host, starts the waiting tasks
/// then.
/// </summary>
/// <remarks>
/// Installed right after <see cref="JobIndexStateFilter"/>: the job index, which is all the release reads, already
/// holds the end of this task. A task that ends out of <c>Waiting</c> held no slot and frees none. The other ways a
/// task leaves a slot without a state change of the job store (a job that is gone) call the release themselves.
/// </remarks>
public sealed class UserSlotReleaseFilter(IServiceScopeFactory scopes, ILogger<UserSlotReleaseFilter> log) : IApplyStateFilter
{
    /// <summary>Whether a task that goes from <paramref name="oldState"/> to <paramref name="newState"/> leaves a slot.</summary>
    internal static bool LeavesASlot(string? oldState, IState? newState) =>
        newState is SucceededState or FailedState or DeletedState
        && oldState != null && TaskStateCatalog.Slot.Contains(oldState);

    /// <inheritdoc />
    public void OnStateApplied(ApplyStateContext context, IWriteOnlyTransaction transaction)
    {
        if (!LeavesASlot(context.OldStateName, context.NewState))
            return;

        // Resolved when a task ends, not when the filter is built: the filters are built while Hangfire is being
        // configured, and the slots need Hangfire's client
        StateFilterGuard.Run(log, context, "starting the waiting tasks of the user", () =>
            scopes.RunAsync<IUserTaskSlots, bool>(async slots =>
            {
                await slots.ReleaseForTaskAsync(context.BackgroundJob.Id);
                return true;
            }).GetAwaiter().GetResult());
    }

    /// <inheritdoc />
    public void OnStateUnapplied(ApplyStateContext context, IWriteOnlyTransaction transaction)
    {
        // No-op: only a state being applied frees a slot
    }
}
