using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.Configuration;
using Registry.Web.Hosting;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary><see cref="IJobsMonitor"/> over the Hangfire job storage.</summary>
public sealed class HangfireJobsMonitor : IJobsMonitor
{
    private const string RecurringKeyPrefix = "recurring-job:";

    private static readonly Dictionary<string, RecurringRunOutcome> Outcomes = new(StringComparer.Ordinal)
    {
        [ProcessingState.StateName] = RecurringRunOutcome.Running,
        [SucceededState.StateName] = RecurringRunOutcome.Done,
        [FailedState.StateName] = RecurringRunOutcome.Failed,
        // A run is scheduled only by its automatic retry
        [ScheduledState.StateName] = RecurringRunOutcome.RetryScheduled,
        [DeletedState.StateName] = RecurringRunOutcome.Skipped
    };

    private readonly JobStorage _storage;
    private readonly IJobStoreReader _reader;

    public HangfireJobsMonitor(JobStorage storage, IConfiguration? configuration = null)
        : this(storage, configuration, RegistryJobsServiceCollectionExtensions.MySqlTablesPrefix)
    {
    }

    internal HangfireJobsMonitor(JobStorage storage, IConfiguration? configuration, string tablesPrefix)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _reader = HangfireMySql.ConnectionString(storage, configuration) is { } connectionString
            ? new MySqlJobStoreReader(connectionString, tablesPrefix)
            : new MonitoringJobStoreReader(storage);
    }

    public IReadOnlyList<JobServerFacts> Servers() => _storage.GetMonitoringApi().Servers().Select(Server).ToList();

    public IReadOnlyList<MonitoredJob> Processing() => _reader.InState(ProcessingState.StateName, 0, -1);

    public IReadOnlyList<QueueFacts> Queues() => _reader.Queues();

    public IReadOnlyDictionary<string, long> StateCounts(params string[] states) => _reader.StateCounts(states);

    public IReadOnlyList<MonitoredJob> JobsInState(string state, int from, int count) =>
        _reader.InState(state, Math.Max(0, from), Math.Clamp(count, 0, IJobsMonitor.MaxJobsPerRead));

    public IReadOnlyList<RecurringFacts> Recurring(IReadOnlyCollection<string> ids)
    {
        var hashes = _reader.Hashes(ids.Select(id => RecurringKeyPrefix + id).ToList());
        var lastIds = hashes.Values.Select(h => h.GetValueOrDefault("LastJobId"))
            .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList();
        var runs = _reader.Jobs(lastIds).ToDictionary(job => job.Id, StringComparer.Ordinal);

        return ids.Select(id => Recurring(id, hashes.GetValueOrDefault(RecurringKeyPrefix + id), runs)).ToList();
    }

    public JobRecord? Job(string jobId)
    {
        if (!_reader.IsJobId(jobId) || _storage.GetMonitoringApi().JobDetails(jobId) is not { } details)
            return null;

        var summary = StoredStates.Read(jobId, details);
        // The API lists the states the newest first
        var history = details.History.Reverse().ToList();
        var parameters = details.Properties;

        return new JobRecord(summary,
            details.CreatedAt is { } created ? StoredStates.Utc(created) : null,
            // The MySQL storage answers the smallest date for a job that does not expire
            details.ExpireAt is { } expire && expire != default(DateTime) ? StoredStates.Utc(expire) : null,
            new JobOrigin(StoredStates.RegistryParameter(parameters, JobParamKeys.OrgSlug),
                StoredStates.RegistryParameter(parameters, JobParamKeys.DsSlug),
                StoredStates.RegistryParameter(parameters, JobParamKeys.UserId), summary.RecurringJobId),
            history.Select(s => new JobStateEntry(s.StateName, StoredStates.Utc(s.CreatedAt), s.Reason)).ToList(),
            Failure(summary.State, history),
            details.Job == null ? details.InvocationData?.Arguments : null,
            RunStarts(history));
    }

    public IReadOnlyList<ConsoleEntry> Console(JobRecord job, int count) =>
        StoredConsole.Newest(_storage, job.Summary.Id, job.RunStarts, count);

    public JobRetention Retention()
    {
        var succeeded = _storage.JobExpirationTimeout;
        if (_storage is InMemoryStorage { Options.MaxExpirationTime: { } longest } && longest < succeeded)
            succeeded = longest;

        // Hangfire never expires a failed job: Failed is not a final state
        return new JobRetention(succeeded, null);
    }

    public IReadOnlyList<TableIdHeadroom> IdHeadroom() => _reader.IdHeadroom();

    // A server is named "machine:kind", to which Hangfire adds the process and a unique part
    private static JobServerFacts Server(ServerDto server)
    {
        var parts = server.Name.Split(':');
        return new JobServerFacts(server.Name, parts[0], parts.Length > 1 ? parts[1] : string.Empty,
            server.Queues?.ToList() ?? [], server.WorkersCount, StoredStates.Utc(server.StartedAt),
            server.Heartbeat is { } heartbeat ? StoredStates.Utc(heartbeat) : null);
    }

    private static RecurringFacts Recurring(string id, IReadOnlyDictionary<string, string>? hash,
        IReadOnlyDictionary<string, MonitoredJob> runs)
    {
        if (hash == null)
            return new RecurringFacts(id, null, null, null, null, RecurringRunOutcome.Never, null, null, null, 0);

        string? Field(string name) => hash.GetValueOrDefault(name) is { Length: > 0 } value ? value : null;
        DateTime? Time(string name) => Field(name) is { } value
            ? StoredStates.Utc(JobHelper.DeserializeDateTime(value))
            : null;

        var lastJobId = Field("LastJobId");
        var run = lastJobId == null ? null : runs.GetValueOrDefault(lastJobId);

        return new RecurringFacts(id, Field("Cron"), Time("NextExecution"), Time("LastExecution"), lastJobId,
            Outcome(lastJobId, run), run?.Duration, run?.Error, Field("Error"),
            int.TryParse(Field("RetryAttempt"), CultureInfo.InvariantCulture, out var attempt) ? attempt : 0);
    }

    private static RecurringRunOutcome Outcome(string? lastJobId, MonitoredJob? run)
    {
        if (run == null)
            return lastJobId == null ? RecurringRunOutcome.Never : RecurringRunOutcome.Expired;

        // Enqueued, and any other state a run waits in
        return Outcomes.GetValueOrDefault(run.State, RecurringRunOutcome.Queued);
    }

    private static JobFailure? Failure(string state, IReadOnlyList<StateHistoryDto> history)
    {
        if (state != FailedState.StateName && state != ScheduledState.StateName)
            return null;

        var data = history.LastOrDefault(s => s.StateName == FailedState.StateName)?.Data;
        return data == null
            ? null
            : new JobFailure(data.TryGetValue("ExceptionType", out var type) ? type : null,
                data.TryGetValue("ExceptionMessage", out var message) ? message : null,
                data.TryGetValue("ExceptionDetails", out var details) ? details : null);
    }

    private static List<DateTime> RunStarts(IEnumerable<StateHistoryDto> history) =>
        history.Where(s => s.StateName == ProcessingState.StateName && s.Data.ContainsKey("StartedAt"))
            .Select(s => JobHelper.DeserializeDateTime(s.Data["StartedAt"]))
            .ToList();
}
