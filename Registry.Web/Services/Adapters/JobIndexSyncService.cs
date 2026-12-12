using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Attributes;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// The recurring JobIndex state synchronization: reconciles JobIndex rows still in
/// <see cref="SyncedStates"/> with the live state of their job in the configured Hangfire storage, and the rows of the
/// tasks of users that still hold a slot of their user after their job ended (<see cref="SyncSlotsAsync"/>).
/// </summary>
/// <remarks>
/// One run at a time across the hosts: an hourly run over many rows can outlast the hour, and two
/// would read and write the same rows (the writes are guarded, the work is wasted). A second run ends at once: the
/// run in progress does the work.
/// </remarks>
[JobExpiration(ExpirationTimeoutInMinutes = 60)]
[AutomaticRetry(Attempts = 1)]
[OneRunAtATime]
public class JobIndexSyncService
{
    /// <summary>
    /// JobIndex row states that can lag behind Hangfire and are reconciled from the live job state:
    /// the legacy initial state and the initial state of an indexed job publication.
    /// </summary>
    internal static readonly string[] SyncedStates = ["Created", IndexingState.StateName];

    /// <summary>
    /// The slot states (<see cref="TaskStateCatalog.Slot"/>) of a task that has been published, which
    /// <see cref="SyncSlotsAsync"/> reconciles: the others are <see cref="SyncedStates"/>.
    /// </summary>
    private static readonly string[] PublishedSlotStates = [.. TaskStateCatalog.Slot.Except(SyncedStates)];

    private readonly IJobIndexQuery _jobIndexQuery;
    private readonly IJobIndexWriter _jobIndexWriter;
    private readonly JobStorage _storage;
    private readonly ILogger<JobIndexSyncService> _logger;
    private readonly ITaskRollback? _rollback;
    private readonly IUserTaskSlots? _slots;

    public JobIndexSyncService(IJobIndexQuery jobIndexQuery, IJobIndexWriter jobIndexWriter, JobStorage storage,
        ILogger<JobIndexSyncService> logger, ITaskRollback? rollback = null, IUserTaskSlots? slots = null)
    {
        _slots = slots;
        _jobIndexQuery = jobIndexQuery ?? throw new ArgumentNullException(nameof(jobIndexQuery));
        _jobIndexWriter = jobIndexWriter ?? throw new ArgumentNullException(nameof(jobIndexWriter));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _rollback = rollback;
    }

    /// <summary>The job as stored by earlier releases: runs with the context's shutdown token.</summary>
    public Task SyncJobIndexStates(PerformContext? context) => SyncJobIndexStates(context, JobCancellation.Of(context));

    public async Task SyncJobIndexStates(PerformContext? context, CancellationToken cancellationToken)
    {
        var console = JobConsole.For(_logger, context);
        console.Info("Starting JobIndex state synchronization");

        try
        {
            var result = await SyncAsync(cancellationToken);
            console.Info("JobIndex state synchronization completed. Updated: {Updated}, Not found: {NotFound}, " +
                         "Changed concurrently: {Skipped}, Slots freed: {Freed}", result.Updated, result.NotFound,
                result.Skipped, result.Freed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            console.Error(ex, "Error during JobIndex state synchronization: {Error}", ex.Message);
            throw;
        }
    }

    /// <summary>Counts of a synchronization pass; <paramref name="Freed"/>: the slots of users it freed (<see cref="SyncSlotsAsync"/>).</summary>
    internal readonly record struct SyncResult(int Updated, int NotFound, int Skipped, int Freed);

    /// <summary>
    /// Reconciles JobIndex rows still in <see cref="SyncedStates"/> with the live state of their job.
    /// A row is written only when the live state differs, and only while it is still in a synced
    /// state, so a row a concurrent writer already advanced keeps its state and telemetry. A job
    /// missing from Hangfire is Deleted.
    /// </summary>
    internal async Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        var rows = new List<Data.Models.JobIndex>();
        foreach (var state in SyncedStates)
        {
            var found = await _jobIndexQuery.GetByStateAsync(state, ct: ct);
            _logger.LogInformation("Found {Count} JobIndex entries with '{State}' state", found.Length, state);
            rows.AddRange(found);
        }

        var monitoringApi = _storage.GetMonitoringApi();
        var updated = 0;
        var notFound = 0;
        var skipped = 0;

        foreach (var jobIndex in rows)
        {
            ct.ThrowIfCancellationRequested();

            // A row that fails is left as it is: the next run reads it again
            var outcome = await BestEffort.GetAsync(() => SyncRowAsync(monitoringApi, jobIndex, ct), ex =>
            {
                _logger.LogWarning(ex, "Error processing job {JobId}", jobIndex.JobId);
                return RowSync.Unchanged;
            }, ct);
            switch (outcome)
            {
                case RowSync.Updated:
                    updated++;
                    break;
                case RowSync.NotFound:
                    notFound++;
                    break;
                case RowSync.Skipped:
                    skipped++;
                    break;
            }
        }

        return new SyncResult(updated, notFound, skipped, await SyncSlotsAsync(ct));
    }

    /// <summary>
    /// Brings in line with the job store the rows of the tasks of users that hold a slot of their user
    /// (<see cref="PublishedSlotStates"/>) while their job is in a state that holds none: it ended (or waits) and the
    /// index filter could not write it (it logs and swallows the failure). Such a row held the slot for good, and the
    /// waiting tasks of its user waited for it; the row takes the state of its job, and those tasks start. A row whose
    /// job is not in the store is left to the sweep of lost jobs, and a row newer than the state of its job is ahead of
    /// it, not behind (the state filter writes the row before the job store commits the change). Run by the
    /// synchronization and at the start of a host (<see cref="Initialization.UserSlotsStartupTask"/>).
    /// </summary>
    /// <returns>The number of slots freed.</returns>
    internal async Task<int> SyncSlotsAsync(CancellationToken ct = default)
    {
        var rows = await _jobIndexQuery.GetUserTasksInStatesAsync(PublishedSlotStates, ct);
        var monitoringApi = _storage.GetMonitoringApi();
        var freed = 0;

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();

            // A row that fails is left as it is: the next run reads it again
            if (await BestEffort.GetAsync(() => SyncSlotRowAsync(monitoringApi, row, ct), ex =>
                {
                    _logger.LogWarning(ex, "Error reconciling the slot of task {JobId}", row.JobId);
                    return false;
                }, ct))
                freed++;
        }

        return freed;
    }

    // One row that holds a slot, against the state of its job: moved to that state when it holds no slot
    private async Task<bool> SyncSlotRowAsync(IMonitoringApi monitoringApi, Data.Models.JobIndex row,
        CancellationToken ct)
    {
        if (monitoringApi.JobDetails(row.JobId)?.History is not { Count: > 0 } history)
            return false;

        var latest = history[0];
        if (TaskStateCatalog.Slot.Contains(latest.StateName) ||
            (row.LastStateChangeUtc ?? row.CreatedAtUtc) > latest.CreatedAt)
            return false;

        if (!await _jobIndexWriter.UpdateStateIfCurrentAsync(row.JobId, [row.CurrentState], latest.StateName,
                latest.CreatedAt, ct))
            return false;

        _logger.LogWarning("Task {JobId} of user {UserId} is {State} in the job store but was still {RowState} in the " +
                           "job index, holding a slot of its user: the index follows the job store", row.JobId,
            row.UserId, latest.StateName, row.CurrentState);
        await ReleaseSlotAsync(row.JobId, [row.CurrentState], ct);
        return true;
    }

    private enum RowSync
    {
        Unchanged,
        Updated,
        NotFound,
        Skipped
    }

    // One row against the live state of its job: written when it differs, Deleted (or Failed) when the job is gone, and
    // left (Skipped) when a concurrent writer changed it meanwhile
    private async Task<RowSync> SyncRowAsync(IMonitoringApi monitoringApi, Data.Models.JobIndex jobIndex,
        CancellationToken ct)
    {
        var jobDetails = monitoringApi.JobDetails(jobIndex.JobId);

        if (jobDetails?.History is not { Count: > 0 } history)
        {
            // Not in Hangfire any more (deleted or expired): Deleted, at the time it was found missing
            _logger.LogDebug("Job {JobId} not found in Hangfire, marking as deleted", jobIndex.JobId);

            // It never ran: a dataset created for it goes (FR-XC-27)
            return await EndLostAsync(jobIndex.JobId, SyncedStates, ct) ? RowSync.NotFound : RowSync.Skipped;
        }

        var latestHistoryEntry = history[0];
        var currentState = latestHistoryEntry.StateName;

        if (currentState == jobIndex.CurrentState)
            return RowSync.Unchanged;

        // The timestamp of Hangfire's state history, not now
        var stateTimestamp = latestHistoryEntry.CreatedAt;

        _logger.LogDebug("Updating job {JobId} from '{RowState}' to '{CurrentState}' with timestamp {Timestamp}",
            jobIndex.JobId, jobIndex.CurrentState, currentState, stateTimestamp);

        if (!await _jobIndexWriter.UpdateStateIfCurrentAsync(jobIndex.JobId, SyncedStates, currentState,
                stateTimestamp, ct))
            return RowSync.Skipped;

        // A task that ended while its row still said Indexing (the state filter could not write it) leaves its slot
        // here: the waiting tasks of its user may start
        if (TaskStateCatalog.IsTerminal(currentState))
            await ReleaseSlotAsync(jobIndex.JobId, SyncedStates, ct);
        return RowSync.Updated;
    }

    /// <summary>
    /// Ends the tasks of jobs lost before this process started: rows still in an active state
    /// (<see cref="TaskStateCatalog.Active"/>) whose last change is before <paramref name="startedUtc"/> and whose
    /// job is missing from the storage become Deleted. The InMemory storage starts empty, so every task the
    /// earlier process left queued or running is such a row; without this they stay Enqueued or Processing
    /// for ever, and Cancel cannot delete their job. A row changed after <paramref name="startedUtc"/> is never
    /// touched: the state filter writes a row before Hangfire commits its job, so a job created meanwhile may
    /// not be visible yet (which is why <see cref="SyncAsync"/> leaves the states after Indexing alone). A task that
    /// ends here is rolled back from its write record (FR-XC-27, §8.2): its job never runs again.
    /// </summary>
    /// <returns>The number of rows ended.</returns>
    internal async Task<int> CloseLostAsync(DateTime startedUtc, int pageSize = 1000, CancellationToken ct = default)
    {
        var monitoringApi = _storage.GetMonitoringApi();
        var closed = 0;

        foreach (var state in TaskStateCatalog.Active)
        {
            // The rows ended leave the state: the next page starts after the rows kept
            var kept = 0;
            while (true)
            {
                var page = await _jobIndexQuery.GetByStateAsync(state, kept, pageSize, ct);
                foreach (var row in page)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((row.LastStateChangeUtc ?? row.CreatedAtUtc) < startedUtc && !Exists(monitoringApi, row.JobId) &&
                        await EndLostAsync(row.JobId, [state], ct))
                    {
                        closed++;
                        continue;
                    }

                    kept++;
                }

                if (page.Length < pageSize)
                    break;
            }
        }

        if (closed > 0)
            _logger.LogWarning("Ended {Count} task(s) whose job was lost when the job storage restarted", closed);
        return closed;
    }

    // Ends the task of a lost job while its row is in one of fromStates; false when the row is kept. A task lost after
    // its commit is not rolled back: it ends Failed, its output kept, with the message that names the sources it had
    // not deleted yet (FR-XC-27), the one the worker gives when such a task runs again. Its message is written first,
    // then the row goes straight to Failed with one guarded change: a crash between the two leaves it active, and the
    // next start ends it again (never Deleted, nor Failed without its message). Any other task ends Deleted and is
    // rolled back from its write record
    private async Task<bool> EndLostAsync(string jobId, IReadOnlyCollection<string> fromStates, CancellationToken ct)
    {
        TaskCommittedLostException? lost = null;
        if (_rollback is { } rollback)
        {
            var readable = true;
            lost = await BestEffort.GetAsync(() => rollback.CommittedLostAsync(jobId, ct), ex =>
            {
                // Kept as it is: the next start reads its record again
                _logger.LogError(ex, "Cannot read the write record of the lost task {JobId}", jobId);
                readable = false;
                return null;
            }, ct);
            if (!readable)
                return false;
        }

        if (lost != null)
        {
            await _jobIndexWriter.UpdateErrorAsync(jobId, nameof(TaskCommittedLostException), lost.Message, ct);
            if (!await _jobIndexWriter.UpdateStateIfCurrentAsync(jobId, fromStates, FailedState.StateName,
                    DateTime.UtcNow, ct))
                return false;

            _logger.LogWarning("The lost task {JobId} had committed its output: it ends Failed ({Message})", jobId,
                lost.Message);
            await ReleaseSlotAsync(jobId, fromStates, ct);
            return true;
        }

        if (!await _jobIndexWriter.UpdateStateIfCurrentAsync(jobId, fromStates, DeletedState.StateName,
                DateTime.UtcNow, ct))
            return false;

        await RollBackLostAsync(jobId, ct);
        await ReleaseSlotAsync(jobId, fromStates, ct);
        return true;
    }

    // A lost job leaves its slot without a state change of the job store, which is what starts the waiting tasks of its
    // user: they start here. A task that was waiting held no slot, and frees none
    private Task ReleaseSlotAsync(string jobId, IReadOnlyCollection<string> fromStates, CancellationToken ct) =>
        _slots is null || fromStates.All(state => state == TaskStateCatalog.Waiting)
            ? Task.CompletedTask
            : BestEffort.RunAsync(() => _slots.ReleaseForTaskAsync(jobId, ct), ex => _logger.LogError(ex,
                "Cannot start the waiting tasks of the user after the lost task {JobId} ended", jobId), ct);

    // A failed rollback is logged: the row ended Deleted, so the startup sweep finishes it at the next start. A record
    // committed after the check of EndLostAsync is not rolled back: the task ends Failed (its message first)
    private async Task RollBackLostAsync(string jobId, CancellationToken ct)
    {
        if (_rollback is not { } rollback)
            return;

        await BestEffort.RunAsync(async () =>
        {
            if (await rollback.RollBackAsync(jobId, null, ct) == TaskRollbackOutcome.Committed)
                await FailCommittedLostAsync(jobId, ct);
        }, ex => _logger.LogError(ex, "Cannot roll back the lost task {JobId}", jobId), ct);
    }

    private async Task FailCommittedLostAsync(string jobId, CancellationToken ct)
    {
        if (await _rollback!.CommittedLostAsync(jobId, ct) is not { } lost)
            return;

        await _jobIndexWriter.UpdateErrorAsync(jobId, nameof(TaskCommittedLostException), lost.Message, ct);
        if (!await _jobIndexWriter.UpdateStateIfCurrentAsync(jobId, [DeletedState.StateName], FailedState.StateName,
                DateTime.UtcNow, ct))
            return;

        _logger.LogWarning("The lost task {JobId} had committed its output: it ends Failed ({Message})", jobId,
            lost.Message);
    }

    // A job id the storage cannot read (a number of the earlier numbering in a GUID storage) is not there
    private bool Exists(IMonitoringApi monitoringApi, string jobId)
    {
        try
        {
            return monitoringApi.JobDetails(jobId) != null;
        }
        catch (FormatException ex)
        {
            _logger.LogDebug(ex, "Job id {JobId} is not one of the storage", jobId);
            return false;
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "Job id {JobId} is not one of the storage", jobId);
            return false;
        }
    }
}
