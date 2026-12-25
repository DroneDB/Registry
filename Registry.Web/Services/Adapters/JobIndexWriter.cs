using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Write operations on the JobIndex table for Hangfire job tracking (upsert, update state, delete).
/// Also invalidates the per-dataset task-list cache after each mutation.
/// </summary>
public class JobIndexWriter(RegistryContext db, ILogger<JobIndexWriter> log,
    IRecordCache cache, ITaskChangeNotifier? notifier = null) : IJobIndexWriter
{
    private const string IndexingStateName = "Indexing";
    private const int MaxPreparationAttempts = 3;

    public async Task<JobIndexPreparationResult> PrepareForPublicationAsync(string jobId, IndexPayload meta,
        DateTime createdAtUtc, string? methodDisplay, CancellationToken ct = default)
    {
        meta.EnsureValid();

        // Publication records carry millisecond precision, which both MySQL datetime(6) and SQLite
        // TEXT columns round-trip exactly, so "same creation time" means "same publication".
        var created = new DateTime(createdAtUtc.Ticks - createdAtUtc.Ticks % TimeSpan.TicksPerMillisecond,
            DateTimeKind.Utc);
        var toolId = string.IsNullOrWhiteSpace(meta.ToolId) ? "build" : meta.ToolId;

        for (var attempt = 1; ; attempt++)
        {
            var existing = await db.JobIndices.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
            if (existing is null)
            {
                var row = new JobIndex { JobId = jobId };
                ApplyFreshIndexingRow(row, meta, created, methodDisplay);
                db.JobIndices.Add(row);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception ex)
                {
                    // The context is scoped and reused (e.g. by the recovery pass): never leave the
                    // failed insert tracked, or the next SaveChanges would replay it.
                    db.Entry(row).State = EntityState.Detached;
                    if (ex is not DbUpdateException || attempt >= MaxPreparationAttempts)
                        throw;

                    // A concurrent preparer inserted the row first: classify against its row instead.
                    log.LogDebug(ex, "JobIndex row of job {JobId} was inserted concurrently; re-reading", jobId);
                    continue;
                }

                await InvalidateTasksListCacheAsync(meta.OrgSlug, meta.DsSlug, ct);
                return JobIndexPreparationResult.Inserted;
            }

            // The row of this publication is never modified, whatever state it reached.
            if (existing.CreatedAtUtc.Ticks == created.Ticks)
                return existing.OrgSlug == meta.OrgSlug && existing.DsSlug == meta.DsSlug &&
                       existing.ToolId == toolId && existing.RequestHash == meta.RequestHash
                    ? JobIndexPreparationResult.Compatible
                    : JobIndexPreparationResult.Incompatible;

            // A different creation time means the job id was reused (e.g. Hangfire in-memory storage
            // restarts its ids after a process restart) and the row belongs to an earlier job.
            if (await TryReplaceWithIndexingRowAsync(jobId, meta, created, methodDisplay, ct))
            {
                log.LogWarning("Replaced JobIndex row of job {JobId} created at {PreviousCreatedAtUtc} " +
                               "(state {PreviousState}) left over from an earlier job with the same id",
                    jobId, existing.CreatedAtUtc, existing.CurrentState);

                if (existing.OrgSlug != meta.OrgSlug || existing.DsSlug != meta.DsSlug)
                    await InvalidateTasksListCacheAsync(existing.OrgSlug, existing.DsSlug, ct);
                await InvalidateTasksListCacheAsync(meta.OrgSlug, meta.DsSlug, ct);
                return JobIndexPreparationResult.Replaced;
            }

            // Another preparer replaced or removed the row concurrently: classify the current row.
            if (attempt >= MaxPreparationAttempts)
                throw new InvalidOperationException(
                    $"JobIndex row of job '{jobId}' kept changing during publication preparation");
        }
    }

    /// <summary>
    /// Overwrites a row whose creation time differs from <paramref name="created"/>. The creation-time
    /// guard is evaluated by the database, so concurrent preparers of the same publication converge:
    /// only the first one writes, and a row that publication already advanced is never reset.
    /// </summary>
    private async Task<bool> TryReplaceWithIndexingRowAsync(string jobId, IndexPayload meta, DateTime created,
        string? methodDisplay, CancellationToken ct)
    {
        var toolId = string.IsNullOrWhiteSpace(meta.ToolId) ? "build" : meta.ToolId;
        var toolVersion = string.IsNullOrWhiteSpace(meta.ToolVersion) ? "1" : meta.ToolVersion;
        // Plain values: an expression tree has no null-conditional access
        var nodeId = meta.Node?.Id;
        var nodeSource = meta.Node?.Source;
        var nodeLabel = meta.Node?.Label;
        var nodeHost = meta.Node?.Host;
        var updated = await db.JobIndices
            .Where(x => x.JobId == jobId && x.CreatedAtUtc != created)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.OrgSlug, meta.OrgSlug)
                .SetProperty(x => x.DsSlug, meta.DsSlug)
                .SetProperty(x => x.Hash, meta.Hash)
                .SetProperty(x => x.Path, meta.Path)
                .SetProperty(x => x.UserId, meta.UserId)
                .SetProperty(x => x.Queue, meta.Queue)
                .SetProperty(x => x.CreatedAtUtc, created)
                .SetProperty(x => x.LastStateChangeUtc, created)
                .SetProperty(x => x.CurrentState, IndexingStateName)
                .SetProperty(x => x.MethodDisplay, methodDisplay)
                .SetProperty(x => x.ToolId, toolId)
                .SetProperty(x => x.ToolVersion, toolVersion)
                .SetProperty(x => x.RequestHash, meta.RequestHash)
                .SetProperty(x => x.ParentJobId, meta.ParentJobId)
                .SetProperty(x => x.WorkflowExecutionId, meta.WorkflowExecutionId)
                .SetProperty(x => x.OutputPathsJson, meta.OutputPathsJson)
                .SetProperty(x => x.TargetLabel, meta.TargetLabel)
                .SetProperty(x => x.WriteRecordJson, meta.WriteRecordJson)
                .SetProperty(x => x.NodeId, nodeId)
                .SetProperty(x => x.NodeSource, nodeSource)
                .SetProperty(x => x.NodeLabel, nodeLabel)
                .SetProperty(x => x.NodeHost, nodeHost)
                .SetProperty(x => x.ProcessingAtUtc, (DateTime?)null)
                .SetProperty(x => x.SucceededAtUtc, (DateTime?)null)
                .SetProperty(x => x.FailedAtUtc, (DateTime?)null)
                .SetProperty(x => x.DeletedAtUtc, (DateTime?)null)
                .SetProperty(x => x.ScheduledAtUtc, (DateTime?)null)
                .SetProperty(x => x.AttemptCount, 0)
                .SetProperty(x => x.ProgressPercent, (int?)null)
                .SetProperty(x => x.PhaseMessage, (string?)null)
                .SetProperty(x => x.ArtifactSizeBytes, (long?)null)
                .SetProperty(x => x.ArtifactSha256, (string?)null)
                .SetProperty(x => x.ErrorType, (string?)null)
                .SetProperty(x => x.ErrorMessage, (string?)null)
                .SetProperty(x => x.LogTailJson, (string?)null)
                .SetProperty(x => x.ProgressUpdatedAtUtc, (DateTime?)null)
                .SetProperty(x => x.WaitingForNode, false)
                .SetProperty(x => x.CancelledBy, (string?)null), ct);
        return updated > 0;
    }

    // Field set of a freshly prepared row: identity from the payload, Indexing state at the original
    // creation time and no telemetry (mirrors the reset in UpsertOnEnqueueAsync).
    private static void ApplyFreshIndexingRow(JobIndex row, IndexPayload meta, DateTime created, string? methodDisplay)
    {
        row.OrgSlug = meta.OrgSlug;
        row.DsSlug = meta.DsSlug;
        row.Hash = meta.Hash;
        row.Path = meta.Path;
        row.UserId = meta.UserId;
        row.Queue = meta.Queue;
        row.CreatedAtUtc = created;
        row.LastStateChangeUtc = created;
        row.CurrentState = IndexingStateName;
        row.MethodDisplay = methodDisplay;
        row.ToolId = string.IsNullOrWhiteSpace(meta.ToolId) ? "build" : meta.ToolId;
        row.ToolVersion = string.IsNullOrWhiteSpace(meta.ToolVersion) ? "1" : meta.ToolVersion;
        row.RequestHash = meta.RequestHash;
        row.ParentJobId = meta.ParentJobId;
        row.WorkflowExecutionId = meta.WorkflowExecutionId;
        row.OutputPathsJson = meta.OutputPathsJson;
        row.TargetLabel = meta.TargetLabel;
        // The write record of an earlier job with the same id is not this task's (FR-XC-27)
        row.WriteRecordJson = meta.WriteRecordJson;
        row.NodeId = meta.Node?.Id;
        row.NodeSource = meta.Node?.Source;
        row.NodeLabel = meta.Node?.Label;
        row.NodeHost = meta.Node?.Host;
        row.ProcessingAtUtc = null;
        row.SucceededAtUtc = null;
        row.FailedAtUtc = null;
        row.DeletedAtUtc = null;
        row.ScheduledAtUtc = null;
        row.AttemptCount = 0;
        row.ProgressPercent = null;
        row.PhaseMessage = null;
        row.ArtifactSizeBytes = null;
        row.ArtifactSha256 = null;
        row.ErrorType = null;
        row.ErrorMessage = null;
        row.LogTailJson = null;
        row.ProgressUpdatedAtUtc = null;
        row.WaitingForNode = false;
        row.CancelledBy = null;
    }

    public async Task ResetForRequeueAsync(string jobId, DateTime requeuedAtUtc, CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
            return;

        // Called AFTER an accepted re-queue: the row is still "Failed" (async stamp not yet
        // visible) or freshly "Enqueued". Refuse anything else - a row already at a live/terminal
        // state belongs to a fresh/final run and its fields must not be wiped. The guard is evaluated by the
        // database, so a run that the job server started meanwhile (Processing) is never moved back, and a failure of
        // that run stamped after the re-queue (a Failed row whose last change is not before requeuedAtUtc) keeps its
        // error. Who cancelled is cleared only on the failed row: a cancel of the queued run is the new run's.
        // Mirror the reset block in UpsertOnEnqueueAsync so a re-queued run starts clean, and show it queued at once
        // (FR-PRC-19). The identity of the task stays: the same job writes the same outputs (OutputPathsJson) under
        // the same label (TargetLabel).
        var now = DateTime.UtcNow;
        var updated = await db.JobIndices
            .Where(x => x.JobId == jobId &&
                        (x.CurrentState == EnqueuedState.StateName || x.CurrentState == WaitingState.StateName ||
                         (x.CurrentState == FailedState.StateName &&
                          (x.LastStateChangeUtc == null || x.LastStateChangeUtc < requeuedAtUtc))))
            .ExecuteUpdateAsync(s => s
                // Reads the state the row leaves, so it is assigned before the state: MySQL and MariaDB assign left to
                // right, and a later expression reads the new value of a column already assigned
                .SetProperty(x => x.CancelledBy,
                    x => x.CurrentState == FailedState.StateName ? (string?)null : x.CancelledBy)
                // A task that waits for a slot of its user is re-queued as waiting: it keeps that state
                .SetProperty(x => x.CurrentState,
                    x => x.CurrentState == WaitingState.StateName ? WaitingState.StateName : EnqueuedState.StateName)
                .SetProperty(x => x.LastStateChangeUtc, now)
                .SetProperty(x => x.ProcessingAtUtc, (DateTime?)null)
                .SetProperty(x => x.SucceededAtUtc, (DateTime?)null)
                .SetProperty(x => x.FailedAtUtc, (DateTime?)null)
                .SetProperty(x => x.DeletedAtUtc, (DateTime?)null)
                .SetProperty(x => x.ScheduledAtUtc, (DateTime?)null)
                .SetProperty(x => x.ProgressPercent, (int?)null)
                .SetProperty(x => x.PhaseMessage, (string?)null)
                .SetProperty(x => x.ArtifactSizeBytes, (long?)null)
                .SetProperty(x => x.ArtifactSha256, (string?)null)
                .SetProperty(x => x.ErrorType, (string?)null)
                .SetProperty(x => x.ErrorMessage, (string?)null)
                .SetProperty(x => x.LogTailJson, (string?)null)
                .SetProperty(x => x.ProgressUpdatedAtUtc, (DateTime?)null)
                .SetProperty(x => x.WaitingForNode, false), ct);

        // The write record is not touched here: the retry resets it by compare-and-swap BEFORE the re-queue
        // (TaskRetry, TaskWriteRecord.ForRequeue), so a run that starts at once never has its record replaced

        await ReloadTrackedAsync(jobId, ct);

        if (updated > 0 && ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
    }

    // A set-based update bypasses the change tracker: a tracked copy of the row reads the stored values again
    private async Task ReloadTrackedAsync(string jobId, CancellationToken ct)
    {
        var local = db.JobIndices.Local.FirstOrDefault(x => x.JobId == jobId);
        if (local != null)
            await db.Entry(local).ReloadAsync(ct);
    }

    public async Task<bool> SetCancelledByAsync(string jobId, string? userId, CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
            return false;

        var active = TaskStateCatalog.Active;
        var updated = userId is not null
            ? await db.JobIndices.Where(x => x.JobId == jobId && active.Contains(x.CurrentState))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CancelledBy, userId), ct)
            : await db.JobIndices.Where(x => x.JobId == jobId && x.CancelledBy != null
                                             && x.CurrentState != DeletedState.StateName)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CancelledBy, (string?)null), ct);

        await ReloadTrackedAsync(jobId, ct);
        if (updated > 0 && ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
        return updated > 0;
    }

    public async Task<bool> SetWaitingForNodeAsync(string jobId, bool waiting, DateTime changedAtUtc,
        CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
            return false;

        var updated = waiting
            ? await db.JobIndices
                .Where(x => x.JobId == jobId && x.CurrentState == ProcessingState.StateName && !x.WaitingForNode)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.WaitingForNode, true), ct)
            // The node started the task: its processing, and the duration shown, start now
            : await db.JobIndices
                .Where(x => x.JobId == jobId && x.WaitingForNode)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.WaitingForNode, false)
                    .SetProperty(x => x.ProcessingAtUtc, changedAtUtc), ct);

        await ReloadTrackedAsync(jobId, ct);
        if (updated > 0 && ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
        return updated > 0;
    }

    public Task UpdateStateAsync(string jobId, string newState, DateTime changedAtUtc,
        CancellationToken ct = default) =>
        ChangeRowAsync(jobId, ji => ApplyStateChange(ji, newState, changedAtUtc), ct);

    public Task MarkEnqueuedAsync(string jobId, string queue, DateTime changedAtUtc, CancellationToken ct = default) =>
        ChangeRowAsync(jobId, ji =>
        {
            ApplyStateChange(ji, EnqueuedState.StateName, changedAtUtc);
            ji.Queue = queue;
        }, ct);

    public async Task<DateTime?> StartAfterLostRunAsync(string jobId, DateTime changedAtUtc,
        CancellationToken ct = default)
    {
        DateTime? lostRunStart = null;
        await ChangeRowAsync(jobId, ji =>
        {
            lostRunStart = ji.CurrentState == ProcessingState.StateName ? ji.LastStateChangeUtc : null;
            var firstStart = ji.ProcessingAtUtc;
            var attempts = ji.AttemptCount;
            ApplyStateChange(ji, ProcessingState.StateName, changedAtUtc);
            ji.ProcessingAtUtc = firstStart ?? changedAtUtc;
            // The same attempt, not one more
            ji.AttemptCount = attempts;
            ji.LogTailJson = LogTailSnapshot.AppendLine(ji.LogTailJson, LostRun.Note, changedAtUtc);
        }, ct);
        return lostRunStart;
    }

    // A change of the tracked row of the job, saved, and the task list of its dataset invalidated; none when it is missing
    private async Task ChangeRowAsync(string jobId, Action<JobIndex> change, CancellationToken ct)
    {
        var ji = await db.JobIndices.AsTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
        {
            // We are not interested in creating a new entry here if it doesn't exist
            log.LogInformation("JobIndexWriter: no existing JobIndex for job {JobId}", jobId);
            return;
        }

        change(ji);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Do not leave the failed update tracked in the reused scoped context.
            db.Entry(ji).State = EntityState.Detached;
            throw;
        }

        // Invalidate task-list cache for the affected dataset
        if (ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
    }

    public async Task<bool> UpdateStateIfCurrentAsync(string jobId, IReadOnlyCollection<string> expectedCurrentStates,
        string newState, DateTime changedAtUtc, CancellationToken ct = default)
    {
        var expected = expectedCurrentStates.ToArray();

        var ji = await db.JobIndices.AsNoTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null || !expected.Contains(ji.CurrentState))
            return false;

        // The expected-state guard is evaluated by the database, so a row a concurrent writer
        // (e.g. JobIndexStateFilter) already advanced is never moved back. Setters mirror
        // ApplyStateChange.
        var updated = await db.JobIndices
            .Where(x => x.JobId == jobId && expected.Contains(x.CurrentState))
            .ExecuteUpdateAsync(s =>
            {
                // MySQL and MariaDB assign left to right, and a later expression reads the new value of a column already
                // assigned: the count, which reads the state the row leaves, must be assigned before the state. A null
                // count stays null (null + 1)
                if (newState == ProcessingState.StateName)
                    s.SetProperty(x => x.AttemptCount, x => x.CurrentState == ProcessingState.StateName
                        ? x.AttemptCount
                        : x.AttemptCount + 1);
                // A new state ends a wait on a processing node: the runner sets the flag again while the node waits
                s.SetProperty(x => x.CurrentState, newState)
                    .SetProperty(x => x.LastStateChangeUtc, changedAtUtc)
                    .SetProperty(x => x.WaitingForNode, false);
                if (newState == ProcessingState.StateName)
                    s.SetProperty(x => x.ProcessingAtUtc, changedAtUtc)
                        .SetProperty(x => x.ErrorType, (string?)null)
                        .SetProperty(x => x.ErrorMessage, (string?)null);
                else if (newState == SucceededState.StateName)
                    s.SetProperty(x => x.SucceededAtUtc, changedAtUtc)
                        .SetProperty(x => x.ErrorType, (string?)null)
                        .SetProperty(x => x.ErrorMessage, (string?)null);
                else if (newState == FailedState.StateName)
                    s.SetProperty(x => x.FailedAtUtc, changedAtUtc);
                else if (newState == DeletedState.StateName)
                    s.SetProperty(x => x.DeletedAtUtc, changedAtUtc);
                else if (newState == ScheduledState.StateName)
                    s.SetProperty(x => x.ScheduledAtUtc, changedAtUtc);
            }, ct);

        // A set-based update bypasses the change tracker: drop any stale tracked copy.
        var local = db.JobIndices.Local.FirstOrDefault(x => x.JobId == jobId);
        if (local != null)
            db.Entry(local).State = EntityState.Detached;

        if (updated == 0)
            return false;

        if (ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
        return true;
    }

    // State stamping of UpdateStateAsync; the set-based update of UpdateStateIfCurrentAsync mirrors it.
    private static void ApplyStateChange(JobIndex ji, string newState, DateTime changedAtUtc)
    {
        // Read before the state changes; a null count stays null
        if (newState == ProcessingState.StateName && ji.CurrentState != ProcessingState.StateName)
            ji.AttemptCount++;
        ji.CurrentState = newState;
        ji.LastStateChangeUtc = changedAtUtc;
        // A new state ends a wait on a processing node: the runner sets the flag again while the node waits
        ji.WaitingForNode = false;
        // A fresh attempt (Processing) or a recovery (Succeeded) supersedes any transient error a
        // prior attempt recorded (e.g. a DdbBusyException auto-retried to success).
        if (newState == ProcessingState.StateName)
        {
            ji.ProcessingAtUtc = changedAtUtc;
            ji.ErrorType = null;
            ji.ErrorMessage = null;
        }
        else if (newState == SucceededState.StateName)
        {
            ji.SucceededAtUtc = changedAtUtc;
            ji.ErrorType = null;
            ji.ErrorMessage = null;
        }
        else if (newState == FailedState.StateName)
            ji.FailedAtUtc = changedAtUtc;
        else if (newState == DeletedState.StateName)
            ji.DeletedAtUtc = changedAtUtc;
        else if (newState == ScheduledState.StateName)
            ji.ScheduledAtUtc = changedAtUtc;
    }

    private static readonly string[] TerminalStates = ["Succeeded", "Failed", "Deleted"];

    public async Task<int> DeleteTerminalBeforeAsync(DateTime cutoffUtc, CancellationToken ct = default)
    {
        // Bulk delete may affect multiple datasets - scan for affected org/ds pairs first
        var affectedOrgDs = new HashSet<(string org, string ds)>();
        var toCheck = await db.JobIndices
            .Where(j => TerminalStates.Contains(j.CurrentState) && j.LastStateChangeUtc < cutoffUtc)
            .Select(j => new { j.OrgSlug, j.DsSlug })
            .ToListAsync(ct);

        foreach (var r in toCheck)
            if (r.OrgSlug != null && r.DsSlug != null)
                affectedOrgDs.Add((r.OrgSlug, r.DsSlug));

        var deleted = await db.JobIndices
            .Where(j => TerminalStates.Contains(j.CurrentState) && j.LastStateChangeUtc < cutoffUtc)
            .ExecuteDeleteAsync(ct);

        foreach (var pair in affectedOrgDs)
            await InvalidateTasksListCacheAsync(pair.org, pair.ds, ct);

        return deleted;
    }

    public async Task<IReadOnlyList<string>> DeleteTerminalForDatasetAsync(string orgSlug, string dsSlug,
        string? toolId = null, CancellationToken ct = default)
    {
        var query = db.JobIndices
            .Where(j => j.OrgSlug == orgSlug && j.DsSlug == dsSlug && TerminalStates.Contains(j.CurrentState));

        if (!string.IsNullOrWhiteSpace(toolId))
            query = query.Where(j => j.ToolId == toolId);

        var ids = await query.Select(j => j.JobId).ToListAsync(ct);
        if (ids.Count == 0)
            return ids;

        await db.JobIndices.Where(j => ids.Contains(j.JobId)).ExecuteDeleteAsync(ct);

        // Invalidate task-list cache for this dataset
        await InvalidateTasksListCacheAsync(orgSlug, dsSlug, ct);

        return ids;
    }

    public async Task<int> DeleteEarlierSucceededBuildsAsync(string orgSlug, string dsSlug, string path, string hash,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(hash);

        var builds = await db.JobIndices.AsNoTracking()
            .Where(j => j.OrgSlug == orgSlug && j.DsSlug == dsSlug && j.ToolId == HeavyToolIds.Build &&
                        j.CurrentState == SucceededState.StateName && j.Path == path)
            .Select(j => new { j.JobId, j.OrgSlug, j.DsSlug, j.Path, j.Hash, j.CreatedAtUtc })
            .ToListAsync(ct);

        // The dataset and the path as they are named (the MariaDB collation matches "Model.obj" to "model.obj"); the
        // newest stays
        var earlier = builds
            .Where(j => string.Equals(j.OrgSlug, orgSlug, StringComparison.Ordinal) &&
                        string.Equals(j.DsSlug, dsSlug, StringComparison.Ordinal) &&
                        string.Equals(j.Path, path, StringComparison.Ordinal) &&
                        (string.IsNullOrEmpty(j.Hash) || string.Equals(j.Hash, hash, StringComparison.Ordinal)))
            .OrderByDescending(j => j.CreatedAtUtc).ThenByDescending(j => j.JobId, StringComparer.Ordinal)
            .Skip(1)
            .Select(j => j.JobId)
            .ToArray();
        if (earlier.Length == 0)
            return 0;

        // Still succeeded: a job run again meanwhile under the same id is a new attempt
        var deleted = await db.JobIndices
            .Where(j => earlier.Contains(j.JobId) && j.CurrentState == SucceededState.StateName)
            .ExecuteDeleteAsync(ct);

        await InvalidateTasksListCacheAsync(orgSlug, dsSlug, ct);

        return deleted;
    }

    public async Task<(bool deleted, string? orgSlug, string? dsSlug)> DeleteTerminalJobByIdAsync(
        string jobId, CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
            return (false, null, null);

        if (!TerminalStates.Contains(ji.CurrentState))
        {
            log.LogInformation("JobIndexWriter.DeleteTerminalJobByIdAsync: job {JobId} is in non-terminal state '{State}', skipping", jobId, ji.CurrentState);
            return (false, null, null);
        }

        var orgSlug = ji.OrgSlug;
        var dsSlug = ji.DsSlug;

        db.JobIndices.Remove(ji);
        await db.SaveChangesAsync(ct);

        if (orgSlug != null && dsSlug != null)
            await InvalidateTasksListCacheAsync(orgSlug, dsSlug, ct);

        log.LogInformation("Deleted terminal JobIndex record for job {JobId} in {Org}/{Ds}", jobId, orgSlug, dsSlug);
        return (true, orgSlug, dsSlug);
    }

    public async Task UpdateProgressAsync(string jobId, int? percent, string? phaseMessage,
        string? logTailJson, DateTime updatedAtUtc, CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
        {
            log.LogInformation("JobIndexWriter.UpdateProgressAsync: no existing JobIndex for job {JobId}", jobId);
            return;
        }

        if (percent.HasValue)
            ji.ProgressPercent = percent;
        if (phaseMessage is not null)
            ji.PhaseMessage = phaseMessage;
        if (logTailJson is not null)
            ji.LogTailJson = logTailJson;
        ji.ProgressUpdatedAtUtc = updatedAtUtc;

        await db.SaveChangesAsync(ct);

        // Invalidate task-list cache for the affected dataset
        if (ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
    }

    public async Task UpdateArtifactAsync(string jobId, long sizeBytes, string? sha256,
        CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
        {
            log.LogInformation("JobIndexWriter.UpdateArtifactAsync: no existing JobIndex for job {JobId}", jobId);
            return;
        }

        ji.ArtifactSizeBytes = sizeBytes;
        ji.ArtifactSha256 = sha256;

        await db.SaveChangesAsync(ct);

        if (ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
    }

    public async Task UpdateErrorAsync(string jobId, string errorType, string? errorMessage,
        CancellationToken ct = default)
    {
        var ji = await db.JobIndices.AsTracking().FirstOrDefaultAsync(x => x.JobId == jobId, ct);
        if (ji is null)
        {
            log.LogInformation("JobIndexWriter.UpdateErrorAsync: no existing JobIndex for job {JobId}", jobId);
            return;
        }

        ji.ErrorType = errorType;
        // The column's limit (JobLogText.UserMessage keeps to it already)
        ji.ErrorMessage = errorMessage is { Length: > JobLogText.UserMessageMaxLength }
            ? errorMessage[..JobLogText.UserMessageMaxLength]
            : errorMessage;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            // Do not leave the failed update tracked in the reused scoped context.
            db.Entry(ji).State = EntityState.Detached;
            throw;
        }

        if (ji.OrgSlug != null && ji.DsSlug != null)
            await InvalidateTasksListCacheAsync(ji.OrgSlug, ji.DsSlug, ct);
    }

    /// <summary>
    /// Removes the per-dataset task-list cache entry.
    /// Used after every mutation to ensure pollers get fresh data immediately.
    /// </summary>
    private async Task InvalidateTasksListCacheAsync(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var cacheKey = CacheCategories.TasksList(orgSlug, dsSlug);
        // Logs and swallows a cache error itself; a list being computed now is not stored
        await cache.RemoveAsync(cacheKey, ct);

        // After the invalidation: a listener that refreshes now reads the new list
        notifier?.Publish(orgSlug, dsSlug);
    }
}
