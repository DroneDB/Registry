using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models;

namespace Registry.Web.Services.Ports;

/// <summary>
/// Result of <see cref="IJobIndexWriter.PrepareForPublicationAsync"/>.
/// </summary>
public enum JobIndexPreparationResult
{
    /// <summary>No row existed; a new <c>Indexing</c> row was inserted.</summary>
    Inserted,

    /// <summary>The row of this publication already exists with a compatible identity; nothing was written.</summary>
    Compatible,

    /// <summary>A row left over from an earlier job with the same id (different creation time) was overwritten.</summary>
    Replaced,

    /// <summary>The row of this publication has a different identity; nothing was written.</summary>
    Incompatible
}

/// <summary>
/// JobIndex upsert/update/delete interface for Hangfire job tracking.
/// </summary>
public interface IJobIndexWriter
{
    /// <summary>
    /// Forward-only, idempotent JobIndex preparation for an indexed job publication. Inserts a missing
    /// row in <c>Indexing</c> with the original creation time. An existing row with the same creation
    /// time (compared in whole milliseconds) belongs to this publication and is never modified in any
    /// state; its identity (org, dataset, tool, request hash) decides between
    /// <see cref="JobIndexPreparationResult.Compatible"/> and <see cref="JobIndexPreparationResult.Incompatible"/>.
    /// A row with a different creation time is left over from an earlier storage incarnation that
    /// reused the job id and is replaced by a fresh <c>Indexing</c> row. Safe for concurrent callers.
    /// </summary>
    Task<JobIndexPreparationResult> PrepareForPublicationAsync(string jobId, IndexPayload meta, DateTime createdAtUtc,
        string? methodDisplay, CancellationToken ct = default);

    Task UpdateStateAsync(string jobId, string newState, DateTime changedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// The change to <c>Enqueued</c> of <see cref="UpdateStateAsync"/>, which also stores the queue the job store put the
    /// job on: the one the task was submitted with is not the one it runs on (the routing filter chooses that at each
    /// change to <c>Enqueued</c>).
    /// </summary>
    Task MarkEnqueuedAsync(string jobId, string queue, DateTime changedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// The start of a run that takes the place of a lost one (<see cref="Jobs.LostRun"/>): the state change to
    /// <c>Processing</c> of <see cref="UpdateStateAsync"/>, except that the task keeps its first start
    /// (<c>ProcessingAtUtc</c>: its duration counts every run, and its wait only the time before the first), and its log
    /// gets <see cref="Jobs.LostRun.Note"/> at <paramref name="changedAtUtc"/>, after the lines of the lost run it stored.
    /// </summary>
    /// <returns>When the lost run started (its change to <c>Processing</c>); null when the row is missing or was not Processing.</returns>
    Task<DateTime?> StartAfterLostRunAsync(string jobId, DateTime changedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// Same state change as <see cref="UpdateStateAsync"/> (state timestamps, error clearing, cache
    /// invalidation), applied only while the row is still in one of <paramref name="expectedCurrentStates"/>.
    /// The guard is evaluated atomically by the database on relational providers, so a concurrent
    /// writer that already advanced the row is never overwritten.
    /// </summary>
    /// <returns><c>true</c> when the row was updated; <c>false</c> when it is missing or not in an expected state.</returns>
    Task<bool> UpdateStateIfCurrentAsync(string jobId, IReadOnlyCollection<string> expectedCurrentStates,
        string newState, DateTime changedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// Deletes all JobIndex records with terminal states (Succeeded, Failed, Deleted)
    /// whose LastStateChangeUtc is before the specified cutoff date.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteTerminalBeforeAsync(DateTime cutoffUtc, CancellationToken ct = default);

    /// <summary>
    /// Deletes every terminal (Succeeded, Failed, Deleted) JobIndex record belonging to
    /// the given dataset, optionally restricted to a single tool. Used by the "clear
    /// concluded tasks" action so the rows disappear from the history instead of lingering
    /// in a terminal state.
    /// </summary>
    /// <returns>The JobIds of the removed records, so the caller can purge their artifacts.</returns>
    Task<IReadOnlyList<string>> DeleteTerminalForDatasetAsync(string orgSlug, string dsSlug,
        string? toolId = null, CancellationToken ct = default);

    /// <summary>
    /// Leaves one task for the build of an entry that waits for files: of the succeeded build jobs of
    /// <paramref name="path"/> for the content <paramref name="hash"/> (a job that names no hash is one of them: it
    /// built the content the entry had), the newest stays and the earlier ones are removed. libddb defers a build
    /// that finds files missing with a normal return, so each attempt ends succeeded and built nothing; the task
    /// lists show the one that stays as the task that waits. Call it only while the entry waits for files for that
    /// content. Jobs that have not ended, failed jobs and the jobs of another path (compared as libddb names it,
    /// case included) or of other content stay.
    /// </summary>
    /// <returns>How many records were removed.</returns>
    Task<int> DeleteEarlierSucceededBuildsAsync(string orgSlug, string dsSlug, string path, string hash,
        CancellationToken ct = default);

    /// <summary>Updates incremental progress, phase message and truncated log tail for a task.</summary>
    Task UpdateProgressAsync(string jobId, int? percent, string? phaseMessage,
        string? logTailJson, DateTime updatedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// Deletes a single terminal (Succeeded/Failed/Deleted) JobIndex record by id.
    /// </summary>
    Task<(bool deleted, string? orgSlug, string? dsSlug)> DeleteTerminalJobByIdAsync(string jobId, CancellationToken ct = default);

    /// <summary>
    /// Clears stale prior-run state (state timestamps, progress, artifact, error fields, the waiting flag and who
    /// cancelled) from a JobIndex record after the job has been re-queued under the same id, and sets its state to
    /// <c>Enqueued</c> at once (<c>Waiting</c> when the re-queue was put to wait for a slot of its user), so that the
    /// list shows the task queued (FR-PRC-19). Call it only when the
    /// re-queue was accepted. No-op unless the row is (freshly stamped) <c>Enqueued</c> or <c>Waiting</c>, or <c>Failed</c> since before
    /// <paramref name="requeuedAtUtc"/> (the time taken before the re-queue), which protects against wiping a row already
    /// at a live/terminal state after a concurrent fresh run has started, or the error of that run when it failed
    /// already. Who cancelled is cleared only on a <c>Failed</c> row.
    /// </summary>
    Task ResetForRequeueAsync(string jobId, DateTime requeuedAtUtc, CancellationToken ct = default);

    /// <summary>Persists produced-artifact metadata (size + SHA-256) for a task.</summary>
    Task UpdateArtifactAsync(string jobId, long sizeBytes, string? sha256, CancellationToken ct = default);

    /// <summary>
    /// Records why a task failed: the exception type name (<c>ErrorType</c>, for administrators and the retry rules) and
    /// the message a reader of the task sees (<c>ErrorMessage</c>, from <c>JobLogText.UserMessage</c>: no server path;
    /// null when there is none).
    /// </summary>
    Task UpdateErrorAsync(string jobId, string errorType, string? errorMessage, CancellationToken ct = default);

    /// <summary>
    /// Records who cancelled a task (<c>CancelledBy</c>, D-038): only the cancel of a user sets it, while the task is
    /// active. A null <paramref name="userId"/> removes it again (the cancel found the task ended), unless the task
    /// is <c>Deleted</c>.
    /// </summary>
    /// <returns>Whether the record changed.</returns>
    Task<bool> SetCancelledByAsync(string jobId, string? userId, CancellationToken ct = default);

    /// <summary>
    /// Records whether a processing node holds the task in its queue (<c>WaitingForNode</c>, D-024). The flag is set
    /// only on a <c>Processing</c> task; when it clears, the processing starts at <paramref name="changedAtUtc"/>
    /// (<c>ProcessingAtUtc</c>), so that the duration counts from the node's start (FR-PRC-37).
    /// </summary>
    /// <returns>Whether the record changed.</returns>
    Task<bool> SetWaitingForNodeAsync(string jobId, bool waiting, DateTime changedAtUtc, CancellationToken ct = default);
}