using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>One job server as far as the load of a queue goes: what it takes, its workers and how many of them are busy.</summary>
/// <param name="Busy">Asked only of a server that takes the queue.</param>
internal readonly record struct ServerLoad(IReadOnlyList<string> Queues, int Workers, Func<int> Busy);

/// <summary>
/// The workers of a queue: those of the servers that take it. A server that takes several queues lends the same workers
/// to each of them.
/// </summary>
internal static class QueueOccupancy
{
    public static QueueWorkers Of(string queue, IEnumerable<ServerLoad> servers)
    {
        var serving = servers.Where(s => s.Queues.Contains(queue, StringComparer.Ordinal)).ToList();
        var total = serving.Sum(s => s.Workers);
        return total == 0 ? new QueueWorkers(0, 0) : new QueueWorkers(total, serving.Sum(s => s.Busy()));
    }
}
