using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Data.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>
/// The build of a dataset that a queued build of the same dataset waits behind, for its row in the task list. A queued
/// build waits behind another task only when every worker of its queue runs a job: with a free worker it waits only for
/// the worker to pick it up, which the job store does at its next poll of the queue, and it waits behind nothing. The
/// build it is said to wait behind is the first build of the dataset that runs on the workers of its queue (the other
/// jobs on them belong to other datasets, which the list of this one does not name).
/// </summary>
public sealed class BuildTurns
{
    private readonly BuildQueueRoutingFilter _routing;
    private readonly ILiveJobServers _servers;

    /// <param name="routing">The rule of the queue each job runs on.</param>
    /// <param name="servers">The live job servers, whose workers are the slots of the queues.</param>
    public BuildTurns(BuildQueueRoutingFilter routing, ILiveJobServers servers)
    {
        _routing = routing;
        _servers = servers;
    }

    /// <summary>
    /// For the task rows <paramref name="rows"/> of one dataset, the build each row waits behind: a build of the dataset
    /// that runs on the workers of its queue, when the row is a queued build and every one of those workers runs a job;
    /// null for the other rows. The workers of a queue are read once, and only for a queue a build waits on.
    /// </summary>
    public Func<JobIndex, JobIndex?> Of(IEnumerable<JobIndex> rows)
    {
        var firstRunning = rows
            .Where(j => j is { ToolId: HeavyToolIds.Build, CurrentState: "Processing", Path: not null })
            .Select(j => (Job: j, Queue: QueueOf(j)))
            .Where(r => r.Queue != null)
            .GroupBy(r => r.Queue!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Job.ProcessingAtUtc).First().Job, StringComparer.Ordinal);
        var allBusy = new Dictionary<string, bool>(StringComparer.Ordinal);

        return job =>
        {
            if (job is not { ToolId: HeavyToolIds.Build, CurrentState: "Enqueued" } || QueueOf(job) is not { } queue
                || !firstRunning.TryGetValue(queue, out var running) || running.JobId == job.JobId)
                return null;

            if (!allBusy.TryGetValue(queue, out var busy))
                allBusy[queue] = busy = _servers.WorkersOf(queue).AllBusy;
            return busy ? running : null;
        };
    }

    private string? QueueOf(JobIndex job) => _routing.QueueFor(job.MethodDisplay, job.ToolId, job.ToolVersion);
}

/// <summary>
/// What the build tasks of a list wait for: the files their entry lacks (<see cref="Files"/>, a succeeded build), or a
/// free worker of their queue (<see cref="Turns"/>, a queued build).
/// </summary>
/// <param name="Files">Which succeeded builds have their entry waiting for files.</param>
/// <param name="Turns">Which queued build waits behind which build of the dataset.</param>
public sealed record TaskListWaits(BuildTaskWaits Files, BuildTurns Turns);
