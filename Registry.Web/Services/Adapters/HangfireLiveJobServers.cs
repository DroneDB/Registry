using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary><see cref="ILiveJobServers"/> from the Hangfire monitoring API: the servers the job store lists by heartbeat.</summary>
public sealed class HangfireLiveJobServers : ILiveJobServers
{
    private readonly JobStorage _storage;

    public HangfireLiveJobServers(JobStorage storage)
    {
        _storage = storage;
    }

    public IReadOnlySet<string> Ids() =>
        _storage.GetMonitoringApi().Servers().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The workers of the live servers that list <paramref name="queue"/>, and the jobs in Processing that one of those
    /// servers runs (a Processing state names the server of its worker). A job that a crashed server left in Processing
    /// names a server that is no longer listed, so it takes no worker.
    /// </summary>
    public QueueWorkers WorkersOf(string queue)
    {
        var monitoring = _storage.GetMonitoringApi();
        var servers = monitoring.Servers().Where(s => s.Queues?.Contains(queue, StringComparer.Ordinal) == true).ToList();
        var total = servers.Sum(s => s.WorkersCount);
        if (total == 0)
            return new QueueWorkers(0, 0);

        var processing = (int)Math.Min(monitoring.ProcessingCount(), int.MaxValue);
        if (processing == 0)
            return new QueueWorkers(total, 0);

        var ids = servers.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var busy = monitoring.ProcessingJobs(0, processing)
            .Count(j => j.Value?.ServerId is { } serverId && ids.Contains(serverId));
        return new QueueWorkers(total, busy);
    }
}
