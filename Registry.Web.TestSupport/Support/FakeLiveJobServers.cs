using System;
using System.Collections.Generic;
using Registry.Web.Services.Ports;

namespace Registry.Web.Test.Support;

/// <summary>
/// The live job servers of a test: the ids it adds to <see cref="Live"/> (none at first), and the workers of each queue
/// it sets in <see cref="Workers"/> (no worker unless set).
/// </summary>
public sealed class FakeLiveJobServers : ILiveJobServers
{
    /// <summary>The servers that are alive now.</summary>
    public HashSet<string> Live { get; } = new(StringComparer.Ordinal);

    /// <summary>The workers of each queue, by queue name.</summary>
    public Dictionary<string, QueueWorkers> Workers { get; } = new(StringComparer.Ordinal);

    /// <summary>How many times the workers of a queue were read.</summary>
    public int WorkerReads { get; private set; }

    public IReadOnlySet<string> Ids() => Live;

    public QueueWorkers WorkersOf(string queue)
    {
        WorkerReads++;
        return Workers.GetValueOrDefault(queue);
    }
}
