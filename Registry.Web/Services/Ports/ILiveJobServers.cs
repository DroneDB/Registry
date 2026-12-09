using System.Collections.Generic;

namespace Registry.Web.Services.Ports;

/// <summary>
/// The job servers that are alive now (on every host that shares the job store). The store keeps the list by heartbeat,
/// so a server that crashed leaves it after its timeout: a worker it named is no longer taken as running.
/// </summary>
public interface ILiveJobServers
{
    /// <summary>The ids of the live servers (what a job's Processing state names as its server).</summary>
    IReadOnlySet<string> Ids();

    /// <summary>
    /// The workers of the live servers that take jobs of <paramref name="queue"/>, and how many of them run a job now.
    /// </summary>
    QueueWorkers WorkersOf(string queue);
}

/// <summary>The workers that take the jobs of a queue (<see cref="Total"/>) and those of them that run a job (<see cref="Busy"/>).</summary>
public readonly record struct QueueWorkers(int Total, int Busy)
{
    /// <summary>
    /// Whether a job of the queue waits for another job to end: every worker that could run it runs a job. With a free
    /// worker it waits only for the worker to pick it up; with no worker at all it waits behind no job either.
    /// </summary>
    public bool AllBusy => Total > 0 && Busy >= Total;
}
