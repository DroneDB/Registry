using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Utilities;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.HeavyTasks.Adapters;

/// <summary>
/// Default <see cref="IUserTaskSlots"/>. The slots a user holds are counted from the job index, never from the job store:
/// the index filter has written the end of a task before the release that follows it runs
/// (<see cref="JobIndexStateFilter"/>, then the release filter), and the one read serves both the admission of a task
/// and the start of the waiting ones (<see cref="IJobIndexQuery.GetUserSlotsAsync"/>). Whoever holds the lock of a
/// user ends by starting the waiting tasks into the slots that are free, so a release that could not take the lock
/// is made by the holder that kept it waiting. The lock
/// (<see cref="UserSlotLock"/>) spans the count and the state change of the job store that follows it, and the filter
/// of the index writes the new state of the job before that change returns, so the next admission counts it.
/// </summary>
public sealed class UserTaskSlots : IUserTaskSlots
{
    private readonly IBackgroundJobClient _client;
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<ProcessingPlatformSettings> _settings;
    private readonly UserSlotLock _lock;
    private readonly ILogger<UserTaskSlots> _log;

    /// <param name="client">Changes the state of the jobs.</param>
    /// <param name="storage">The job storage that holds the lock of a user.</param>
    /// <param name="scopes">Gives the scope of the job index (this service is a singleton: filters and the enqueuer call it).</param>
    /// <param name="settings">Where <see cref="ProcessingPlatformSettings.MaxConcurrentTasksPerUser"/> is.</param>
    /// <param name="log">The log.</param>
    /// <param name="configuration">Names the MySQL job database, when there is one.</param>
    public UserTaskSlots(IBackgroundJobClient client, JobStorage storage, IServiceScopeFactory scopes,
        IOptions<ProcessingPlatformSettings> settings, ILogger<UserTaskSlots> log, IConfiguration? configuration = null)
        : this(client, scopes, settings, new UserSlotLock(storage, configuration), log)
    {
    }

    /// <param name="client">Changes the state of the jobs.</param>
    /// <param name="scopes">Gives the scope of the job index.</param>
    /// <param name="settings">Where <see cref="ProcessingPlatformSettings.MaxConcurrentTasksPerUser"/> is.</param>
    /// <param name="userLock">The lock of a user's slots.</param>
    /// <param name="log">The log.</param>
    internal UserTaskSlots(IBackgroundJobClient client, IServiceScopeFactory scopes,
        IOptions<ProcessingPlatformSettings> settings, UserSlotLock userLock, ILogger<UserTaskSlots> log)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _lock = userLock ?? throw new ArgumentNullException(nameof(userLock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    // At least one: a limit of 0 would hold every task for ever
    private int Limit => Math.Max(1, _settings.Value.MaxConcurrentTasksPerUser);

    /// <inheritdoc />
    public async Task<bool> AdmitAsync(string jobId, string userId, string expectedState, IState destination,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(destination);

        using var lease = _lock.Acquire(userId);

        // The tasks that wait go first, oldest first, into the slots that are free (an end can be in the index before
        // its release has the lock): the task admitted here never overtakes them, it takes a slot only if one is left
        var running = StartWaiting(userId, await ReadAsync(userId, jobId, ct));
        var waits = running >= Limit;

        var moved = _client.ChangeState(jobId, waits ? new WaitingState() : destination, expectedState);
        if (moved && waits)
            _log.LogInformation(
                "Task {TaskId} of user {UserId} waits: the user has {Running} running tasks, the most it runs at once is {Limit}",
                jobId, userId, running, Limit);

        // Only a holder of this lock puts a task in Waiting, and all that waited have been started up to the limit above:
        // when this task is not waiting, none is. When it is, the user is at its limit, and an end written to the index
        // since the read above (whose release is waiting for this lock) has freed a slot that only this loop will use
        if (waits)
            StartWaiting(userId, await ReadAsync(userId, null, ct));
        return moved;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        using var lease = _lock.Acquire(userId);
        StartWaiting(userId, await ReadAsync(userId, null, ct));
    }

    // Starts the oldest waiting tasks while the user has free slots, and returns how many slots it holds after that. Under
    // the lock of the user, from a read of the job index made under it. A task that cannot be moved was cancelled (or
    // lost) meanwhile: the next one goes in its place
    private int StartWaiting(string userId, UserSlots slots)
    {
        var running = slots.Occupied;
        foreach (var task in slots.Waiting)
        {
            if (running >= Limit)
                break;

            if (!_client.ChangeState(task.JobId, new EnqueuedState(QueueOf(task)), WaitingState.StateName))
            {
                _log.LogInformation("Task {TaskId} of user {UserId} is no longer waiting: it is not started", task.JobId,
                    userId);
                continue;
            }

            _log.LogInformation(
                "Task {TaskId} of user {UserId} starts after waiting: the user has {Running} running tasks, the most it runs at once is {Limit}",
                task.JobId, userId, running, Limit);
            running++;
        }

        return running;
    }

    /// <inheritdoc />
    public async Task ReleaseForTaskAsync(string jobId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var userId = await _scopes.RunAsync<IJobIndexQuery, string?>(query => query.GetUserOfTaskAsync(jobId, ct));
        if (userId != null)
            await ReleaseAsync(userId, ct);
    }

    /// <inheritdoc />
    public async Task<bool> RequeueAsync(string jobId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var userId = await _scopes.RunAsync<IJobIndexQuery, string?>(query => query.GetUserOfTaskAsync(jobId, ct));
        return userId is null
            ? _client.Requeue(jobId, FailedState.StateName)
            : await AdmitAsync(jobId, userId, FailedState.StateName, new EnqueuedState(), ct);
    }

    // A fresh scope, so that the read sees what the index filter committed on its own connection
    private Task<UserSlots> ReadAsync(string userId, string? exceptJobId, CancellationToken ct) =>
        _scopes.RunAsync<IJobIndexQuery, UserSlots>(query => query.GetUserSlotsAsync(userId, exceptJobId, ct));

    // The queue of the task as it was submitted; the routing filter moves it to the queue of its tool
    private static string QueueOf(WaitingTask task) =>
        string.IsNullOrWhiteSpace(task.Queue) ? JobQueues.Tasks : task.Queue;
}
