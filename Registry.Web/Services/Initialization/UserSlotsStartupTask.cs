using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Hosting;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Initialization;

/// <summary>
/// Background startup task of every host: starts the tasks that were waiting for a slot of their user when the earlier
/// process stopped, for each user that has some, while the user has free slots. A waiting task survives the restart of
/// a persistent job storage in its state, and the task of its user that was to start it may have ended while no host ran
/// (or while a start failed); this is the start of a host acting on the state it finds, like the end of a task does. It runs
/// after the sweep of the lost jobs, which ends the waiting tasks an InMemory storage lost. A user whose start fails is
/// logged as an error and the others still start.
/// </summary>
internal sealed class UserSlotsStartupTask : IBackgroundStartupTask
{
    private readonly IJobIndexQuery _query;
    private readonly IUserTaskSlots _slots;
    private readonly ILogger<UserSlotsStartupTask> _log;

    public UserSlotsStartupTask(IJobIndexQuery query, IUserTaskSlots slots, ILogger<UserSlotsStartupTask> log)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
        _slots = slots ?? throw new ArgumentNullException(nameof(slots));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var userId in await _query.GetUsersWithWaitingTasksAsync(stoppingToken))
        {
            stoppingToken.ThrowIfCancellationRequested();
            await BestEffort.RunAsync(() => _slots.ReleaseAsync(userId, stoppingToken),
                ex => _log.LogError(ex, "Cannot start the waiting tasks of user {UserId} at the start of the host", userId),
                stoppingToken);
        }
    }
}
