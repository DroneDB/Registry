using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Hangfire.States;
using Hangfire.Storage;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The reads over the monitoring API, for the storages other than MySQL (InMemory, where every read is in the memory of
/// the process). It can not list the jobs of the states of the application.
/// </summary>
internal sealed class MonitoringJobStoreReader(JobStorage storage) : IJobStoreReader
{
    // The ids of the jobs of each state the API lists
    private static readonly Dictionary<string, Func<IMonitoringApi, IEnumerable<string>>> Lists =
        new(StringComparer.Ordinal)
        {
            [EnqueuedState.StateName] = m => m.Queues().SelectMany(q => Enqueued(m, q.Name).Keys),
            [ScheduledState.StateName] = m => m.ScheduledJobs(0, Int(m.ScheduledCount())).Select(j => j.Key),
            [ProcessingState.StateName] = m => m.ProcessingJobs(0, Int(m.ProcessingCount())).Select(j => j.Key),
            [SucceededState.StateName] = m => m.SucceededJobs(0, Int(m.SucceededListCount())).Select(j => j.Key),
            [FailedState.StateName] = m => m.FailedJobs(0, Int(m.FailedCount())).Select(j => j.Key),
            [DeletedState.StateName] = m => m.DeletedJobs(0, Int(m.DeletedListCount())).Select(j => j.Key)
        };

    public bool IsJobId(string id) => !string.IsNullOrWhiteSpace(id);

    public IReadOnlyList<QueueFacts> Queues()
    {
        var monitoring = storage.GetMonitoringApi();
        return monitoring.Queues()
            .Select(queue => (queue.Name, Jobs: Enqueued(monitoring, queue.Name)))
            .Where(queue => queue.Jobs.Count > 0)
            .Select(queue => new QueueFacts(queue.Name, queue.Jobs.Count,
                queue.Jobs.Values.Min(at => at) is { } oldest ? StoredStates.Utc(oldest) : null))
            .ToList();
    }

    public IReadOnlyDictionary<string, long> StateCounts(IReadOnlyCollection<string> states)
    {
        var monitoring = storage.GetMonitoringApi();
        return (states.Count == 0 ? Lists.Keys : states)
            .Distinct(StringComparer.Ordinal)
            .Select(state => (State: state, Count: (long)Ids(monitoring, state).Count))
            .Where(r => r.Count > 0)
            .ToDictionary(r => r.State, r => r.Count, StringComparer.Ordinal);
    }

    public IReadOnlyList<MonitoredJob> InState(string state, int from, int count)
    {
        var page = Jobs(Ids(storage.GetMonitoringApi(), state))
            .OrderByDescending(job => job.StateAt)
            .Skip(from);
        return (count < 0 ? page : page.Take(count)).ToList();
    }

    public IReadOnlyList<MonitoredJob> Jobs(IReadOnlyCollection<string> ids)
    {
        var monitoring = storage.GetMonitoringApi();
        return ids.Select(id => (Id: id, Details: monitoring.JobDetails(id)))
            .Where(job => job.Details != null)
            .Select(job => StoredStates.Read(job.Id, job.Details))
            .ToList();
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Hashes(IReadOnlyCollection<string> keys)
    {
        using var connection = storage.GetConnection();
        return keys.Select(key => (Key: key, Fields: connection.GetAllEntriesFromHash(key)))
            .Where(hash => hash.Fields != null)
            .ToDictionary(hash => hash.Key,
                hash => (IReadOnlyDictionary<string, string>)hash.Fields, StringComparer.Ordinal);
    }

    /// <summary>No table, no ids to run out of.</summary>
    public IReadOnlyList<TableIdHeadroom> IdHeadroom() => [];

    // The jobs of a queue that are still Enqueued, with when they were enqueued: the queue keeps a deleted job until a
    // worker takes it, and lists a requeued one twice
    private static Dictionary<string, DateTime?> Enqueued(IMonitoringApi monitoring, string queue)
    {
        var jobs = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var (id, job) in monitoring.EnqueuedJobs(queue, 0, Int(monitoring.EnqueuedCount(queue))))
        {
            if (job?.State == EnqueuedState.StateName)
                jobs[id] = job.EnqueuedAt;
        }

        return jobs;
    }

    private static List<string> Ids(IMonitoringApi monitoring, string state) =>
        Lists.TryGetValue(state, out var list) ? list(monitoring).ToList() : [];

    private static int Int(long count) => (int)Math.Min(count, int.MaxValue);
}
