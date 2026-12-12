using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Hosting;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Initialization;

/// <summary>
/// Background startup task of every host: starts the tasks that were waiting for a slot of their user when the earlier
/// process stopped, for each user that has some, while the user has free slots. A waiting task survives the restart of
/// a persistent job storage in its state, and the task of its user that was to start it may have ended while no host ran
/// (or while a start failed); this is the start of a host acting on the state it finds, like the end of a task does. It runs
/// after the sweep of the lost jobs, which ends the waiting tasks an InMemory storage lost. First the rows that still hold
/// a slot of their user while their job has ended are brought in line with the job store
/// (<see cref="JobIndexSyncService.SyncSlotsAsync"/>): an end the job index never received would keep the slot taken. A
/// user whose start fails is logged as an error and the others still start.
/// </summary>
internal sealed class UserSlotsStartupTask : IBackgroundStartupTask
{
    private readonly IJobIndexQuery _query;
    private readonly IUserTaskSlots _slots;
    private readonly JobIndexSyncService _sync;
    private readonly ILogger<UserSlotsStartupTask> _log;

    public UserSlotsStartupTask(IJobIndexQuery query, IUserTaskSlots slots, JobIndexSyncService sync,
        ILogger<UserSlotsStartupTask> log)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
        _slots = slots ?? throw new ArgumentNullException(nameof(slots));
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await BestEffort.RunAsync(() => _sync.SyncSlotsAsync(stoppingToken),
            ex => _log.LogError(ex, "Cannot bring the slots of the users in line with the job store at the start of the host"),
            stoppingToken);

        foreach (var userId in await _query.GetUsersWithWaitingTasksAsync(stoppingToken))
        {
            stoppingToken.ThrowIfCancellationRequested();
            await BestEffort.RunAsync(() => _slots.ReleaseAsync(userId, stoppingToken),
                ex => _log.LogError(ex, "Cannot start the waiting tasks of user {UserId} at the start of the host", userId),
                stoppingToken);
        }
    }
}
