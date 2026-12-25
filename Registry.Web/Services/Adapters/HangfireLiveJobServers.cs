using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary><see cref="ILiveJobServers"/> from the job store: the servers it lists by heartbeat.</summary>
public sealed class HangfireLiveJobServers : ILiveJobServers
{
    private readonly IJobsMonitor _monitor;

    public HangfireLiveJobServers(IJobsMonitor monitor)
    {
        _monitor = monitor;
    }

    public IReadOnlySet<string> Ids() => _monitor.Servers().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The workers of the live servers that list <paramref name="queue"/>, and the jobs in Processing that one of those
    /// servers runs (a Processing state names the server of its worker). A job that a crashed server left in Processing
    /// names a server that is no longer listed, so it takes no worker.
    /// </summary>
    public QueueWorkers WorkersOf(string queue)
    {
        // Read once, and only when some server takes the queue
        var running = new Lazy<ILookup<string?, MonitoredJob>>(() => _monitor.Processing().ToLookup(j => j.ServerId,
            StringComparer.Ordinal));

        return QueueOccupancy.Of(queue, _monitor.Servers()
            .Select(s => new ServerLoad(s.Queues, s.Workers, () => running.Value[s.Name].Count())));
    }
}
