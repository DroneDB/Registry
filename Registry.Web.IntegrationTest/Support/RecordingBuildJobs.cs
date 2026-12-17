using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;

namespace Registry.Web.Test.Support;

/// <summary>A queued job of the job store as the build job reads it: its id and what it was queued with.</summary>
public sealed record RecordedJob(string Id, IndexPayload Meta);

/// <summary>
/// The job store of a test of builds: each indexed job is kept with its state and gets its row in the job index, as
/// the state filter writes it; a delete from a state changes both, as Hangfire's state change does.
/// </summary>
public sealed class RecordingBuildJobs(RegistryContext index) : IBackgroundJobsProcessor
{
    private readonly List<RecordedJob> _queued = [];
    private readonly Dictionary<string, JobStatus> _states = new(StringComparer.Ordinal);

    public IReadOnlyList<RecordedJob> Waiting() =>
        [.. _queued.Where(j => _states[j.Id] == JobStatus.Enqueued && j.Meta is { ToolId: "build", Path: not null })];

    public JobStatus StateOf(string id) => _states.GetValueOrDefault(id, JobStatus.Unknown);

    public void Start(string id) => Set(id, JobStatus.Processing);

    public void Ended(string id) => Set(id, JobStatus.Succeeded);

    public string EnqueueIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta) => Record(meta);

    public string EnqueueIndexed<T>(Expression<Func<T, Task>> methodCall, IndexPayload meta) => Record(meta);

    public string ScheduleIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta, TimeSpan delay) =>
        Record(meta, JobStatus.Scheduled);

    public bool Delete(string jobId, string fromState)
    {
        if (StateOf(jobId).ToString() != fromState)
            return false;
        Set(jobId, JobStatus.Deleted);
        return true;
    }

    public bool Delete(string jobId) => Delete(jobId, StateOf(jobId).ToString());

    public JobStatus GetJobStatus(string jobId) => StateOf(jobId);

    public string Enqueue<T>(Expression<Func<T, Task>> methodCall) => throw new NotSupportedException();

    public string Schedule<T>(Expression<Action<T>> methodCall, TimeSpan delay) =>
        throw new NotSupportedException();

    public string Schedule<T>(Expression<Func<T, Task>> methodCall, TimeSpan delay) =>
        throw new NotSupportedException();

    public bool Requeue(string jobId) => false;

    public StoredJob? GetStoredJob(string jobId) => null;

    public string? GetJobParameter(string jobId, string name) => null;

    private string Record(IndexPayload meta, JobStatus state = JobStatus.Enqueued)
    {
        var id = (_states.Count + 1).ToString(CultureInfo.InvariantCulture);
        _queued.Add(new RecordedJob(id, meta));
        _states[id] = state;
        index.JobIndices.Add(new JobIndex
        {
            JobId = id, OrgSlug = meta.OrgSlug, DsSlug = meta.DsSlug, Path = meta.Path, Hash = meta.Hash,
            CurrentState = state.ToString(), CreatedAtUtc = DateTime.UtcNow, ToolId = meta.ToolId
        });
        index.SaveChanges();
        return id;
    }

    private void Set(string id, JobStatus state)
    {
        _states[id] = state;
        var row = index.JobIndices.Single(r => r.JobId == id);
        row.CurrentState = state.ToString();
        index.SaveChanges();
    }
}
