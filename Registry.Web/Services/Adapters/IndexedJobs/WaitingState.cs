using System.Collections.Generic;
using Hangfire.States;
using Registry.Web.Services.HeavyTasks;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// The state of a task whose user already has as many running tasks as the server lets one user run
/// (<c>MaxConcurrentTasksPerUser</c>): it is accepted, and no worker takes it, because Hangfire hands a worker the jobs of
/// its queues only (<see cref="EnqueuedState"/>). It stays here, whatever happens to the process, until a task of the
/// same user leaves its slot and the server moves it to <see cref="EnqueuedState"/> (<c>IUserTaskSlots</c>), or until
/// it is cancelled.
/// </summary>
public sealed class WaitingState : IState
{
    /// <summary>The state name, as the job index and the clients know it.</summary>
    public const string StateName = TaskStateCatalog.Waiting;

    /// <inheritdoc />
    public string Name => StateName;

    /// <inheritdoc />
    public string Reason => "Waiting for another task of the user to end";

    /// <inheritdoc />
    public bool IsFinal => false;

    /// <inheritdoc />
    public bool IgnoreJobLoadException => false;

    /// <inheritdoc />
    public Dictionary<string, string> SerializeData() => [];
}
