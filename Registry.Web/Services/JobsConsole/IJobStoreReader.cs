using System.Collections.Generic;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The reads of <see cref="HangfireJobsMonitor"/> that depend on the storage: the monitoring API has no batched form of
/// them, so the MySQL storage, which production reads every few seconds, has its own.
/// </summary>
internal interface IJobStoreReader
{
    /// <summary>Whether <paramref name="id"/> has the form of a job id of this storage.</summary>
    bool IsJobId(string id);

    IReadOnlyList<QueueFacts> Queues();

    IReadOnlyDictionary<string, long> StateCounts(IReadOnlyCollection<string> states);

    /// <summary>The jobs of a state, the newest state change first.</summary>
    IReadOnlyList<MonitoredJob> InState(string state, int from, int count);

    /// <summary>Those of <paramref name="ids"/> that the store still has, in no particular order.</summary>
    IReadOnlyList<MonitoredJob> Jobs(IReadOnlyCollection<string> ids);

    /// <summary>The fields of each of the hashes <paramref name="keys"/> that exists.</summary>
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Hashes(IReadOnlyCollection<string> keys);

    IReadOnlyList<TableIdHeadroom> IdHeadroom();
}
