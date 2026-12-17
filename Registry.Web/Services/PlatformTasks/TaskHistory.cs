using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.Extensions.Options;
using Registry.Web.Services.Managers;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Models;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>What a dataset's tasks did: the list, a task's status, its log and its result (out of <c>TasksManager</c>).</summary>
public sealed class TaskHistory
{
    private const int MaxTake = 200;

    // The canonical first page lives a minute: JobIndexWriter removes it on every change of the dataset's tasks
    private static readonly RecordCacheOptions TasksListCacheOptions = RecordCacheOptions.For(TimeSpan.FromSeconds(60));

    private readonly IJobIndexQuery _query;
    private readonly IRecordCache _cache;
    private readonly TaskAuthorizer _authorizer;
    private readonly TaskArtifactStore _artifacts;
    private readonly BuildTaskWaits _waits;
    private readonly BuildTurns _turns;
    private readonly ProcessingPlatformSettings _settings;
    private readonly TaskUserNames? _userNames;

    public TaskHistory(IJobIndexQuery query, IRecordCache cache, TaskAuthorizer authorizer,
        TaskArtifactStore artifacts, TaskListWaits waits, IOptions<ProcessingPlatformSettings> platformSettings,
        TaskUserNames? userNames = null)
    {
        _query = query;
        _cache = cache;
        _authorizer = authorizer;
        _artifacts = artifacts;
        _waits = waits.Files;
        _turns = waits.Turns;
        _settings = platformSettings.Value;
        _userNames = userNames;
    }

    /// <summary>The page of the dataset's task history, newest first, with the entity tag of the page.</summary>
    public async Task<TaskListPage> ListPageAsync(string orgSlug, string dsSlug, string? toolId, string? state,
        int skip, int take, CancellationToken ct = default)
    {
        var dataset = await _authorizer.ResolveTasksAsync(orgSlug, dsSlug, ct);
        // The actions of a row are the caller's (D-024): they are added after the cache, which every reader of the
        // dataset shares, and the entity tag is that of the page the caller gets
        var caller = await _authorizer.CallerAsync(dataset.Dataset);

        var clampedTake = Math.Clamp(take, 1, MaxTake);

        // Canonical shape (no filters, skip=0): serve from distributed cache.
        // Filtered queries bypass cache to avoid combinator explosion of cache keys.
        // Safety: the write-through invalidation in JobIndexWriter covers all mutations.
        var useCache = string.IsNullOrWhiteSpace(toolId) && string.IsNullOrWhiteSpace(state) && skip == 0;

        if (!useCache)
        {
            var filter = new JobIndexQueryFilter(orgSlug, dsSlug, toolId, state,
                Skip: Math.Max(0, skip), Take: clampedTake);
            var rows = await _query.QueryAsync(filter, ct);
            var page = ForCaller(await ListedAsync(rows, _waits.Find(rows, () => dataset.Ddb), ct), caller);
            return new TaskListPage(page, ETagOf(JsonSerializer.SerializeToUtf8Bytes(page), clampedTake));
        }

        // The cached payload is always the canonical page (first MaxTake rows) so that a
        // request with a small take cannot poison later requests asking for more rows. The builds that wait for files
        // are in it: an entry stops waiting when a file it waits for is added, which queues its build, a change of the
        // dataset's tasks that removes the page. The page is computed once for the concurrent readers, by the history of
        // the cache's own scope: a reader that goes away first takes its scope (its database context) with it
        var key = dataset.Key;
        var cachedBytes = await _cache.GetOrCreateBytesAsync<TaskHistory>(CacheCategories.TasksList(orgSlug, dsSlug),
            (history, token) => history.CanonicalPageAsync(orgSlug, dsSlug, key, token), TasksListCacheOptions, ct);
        var canonical = JsonSerializer.Deserialize<ListedTask[]>(cachedBytes) ?? [];

        // The tag of the page the caller gets: its actions are part of it
        var cachedPage = ForCaller(canonical.Length > clampedTake ? canonical[..clampedTake] : canonical, caller);
        return new TaskListPage(cachedPage, ETagOf(JsonSerializer.SerializeToUtf8Bytes(cachedPage), clampedTake));
    }

    // The canonical page (the first MaxTake rows, without filters) of the dataset, as every reader shares it: the rows
    // without the caller's actions, serialized
    private async Task<byte[]> CanonicalPageAsync(string orgSlug, string dsSlug, DatasetKey dataset, CancellationToken ct)
    {
        var rows = await _query.QueryAsync(new JobIndexQueryFilter(orgSlug, dsSlug, null, null, Skip: 0, Take: MaxTake),
            ct);
        return JsonSerializer.SerializeToUtf8Bytes(await ListedAsync(rows, _waits.Find(rows, dataset), ct));
    }

    /// <summary>
    /// A row of the task list without what depends on the caller (its actions, the host in its node label): the summary, the
    /// user the task belongs to, whether the task committed its result (FR-XC-27) and the host of the node it ran on, which
    /// only a caller with write access to the dataset is shown (the summary holds the title alone).
    /// </summary>
    internal sealed record ListedTask(string? UserId, TaskSummaryDto Task, bool Committed = false, string? NodeHost = null,
        string? NodeSource = null);

    private static TaskSummaryDto[] ForCaller(IEnumerable<ListedTask> rows, TaskCaller caller) =>
        [.. rows.Select(r => r.Task with
        {
            Actions = caller.ActionsOn(r.Task.State, r.UserId, r.Committed, r.Task.ToolId, r.NodeSource),
            NodeLabel = NodeLabelFor(r.Task.NodeLabel, r.NodeHost, caller.CanWrite)
        })];

    /// <summary>
    /// What a caller reads as the node of a task: <c>"{label} @ {host}"</c> when it writes to the dataset and the node has a
    /// host (an organization's node), the label alone otherwise, null when the task has no label.
    /// </summary>
    internal static string? NodeLabelFor(string? label, string? host, bool canWrite) =>
        string.IsNullOrEmpty(label) ? null : canWrite && !string.IsNullOrEmpty(host) ? $"{label} @ {host}" : label;

    // Weak: equal tags mean the same tasks, not byte-identical bodies
    private static string ETagOf(byte[] content, int take) =>
        $"W/\"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content).AsSpan(0, 12))}-{take}\"";

    /// <summary>The full status of a task, including its log tail and artifact descriptor.</summary>
    public async Task<TaskStatusDto> GetStatusAsync(string orgSlug, string dsSlug, string id,
        CancellationToken ct = default)
    {
        var job = await _authorizer.LoadToReadAsync(orgSlug, dsSlug, id, ct);
        var missing = await MissingFilesOfAsync(job, orgSlug, dsSlug, ct);
        var dataset = await _authorizer.ResolveDatasetAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct);
        var caller = await _authorizer.CallerAsync(dataset.Dataset);
        var cancelledBy = await CancelledByAsync(job, ct);

        var (cursor, lines) = LogOf(job, cancelledBy);
        return new TaskStatusDto(
            job.JobId, job.ToolId, job.ToolVersion, job.CurrentState,
            new TaskProgressDto(job.ProgressPercent, job.PhaseMessage, null),
            job.CreatedAtUtc, job.ProcessingAtUtc, TaskJobHelpers.FinishedAt(job),
            job.ParentJobId, job.WorkflowExecutionId,
            cursor, lines, BuildArtifactDto(job, orgSlug, dsSlug),
            job.ErrorMessage ?? job.ErrorType, missing != null, missing,
            job.TargetLabel, caller.ActionsOn(job.CurrentState, job.UserId,
                TaskWriteRecord.IsCommitted(job.WriteRecordJson), job.ToolId, job.NodeSource),
            job.WaitingForNode, cancelledBy);
    }

    // The name of the user who cancelled the task (D-038), or null
    private async Task<string?> CancelledByAsync(JobIndex job, CancellationToken ct)
    {
        if (job.CancelledBy is null)
            return null;
        var names = await NamesOfAsync([job.CancelledBy], ct);
        return names.GetValueOrDefault(job.CancelledBy, job.CancelledBy);
    }

    private async Task<IReadOnlyDictionary<string, string>> NamesOfAsync(IEnumerable<string?> userIds,
        CancellationToken ct) =>
        _userNames is null ? new Dictionary<string, string>() : await _userNames.ResolveAsync(userIds, ct);

    /// <summary>
    /// The log of a task: its tail and, for a task that a user cancelled, a last line that says who did (FR-PRC-20).
    /// The line is added when the log is read, after the job's own last write of its tail, which cannot remove it.
    /// <para>
    /// The log of a cancelled task ends at its cancel, so it stays in time order with that line last. The run learns of
    /// the cancel a moment after it is recorded (a photogrammetry run polls its node until then, then copies the node's
    /// last output), and the lines it writes meanwhile are stamped after the cancel: they are left out, from the first
    /// line stamped after it, and the cancel line says how many. The cursor counts the lines shown, so those lines never
    /// move it.
    /// </para>
    /// </summary>
    private static (long Cursor, IReadOnlyList<string> Lines) LogOf(JobIndex job, string? cancelledBy)
    {
        var snapshot = LogTailSnapshot.Parse(job.LogTailJson);
        if (cancelledBy is null || job.CurrentState != DeletedState.StateName)
            return (snapshot.Cursor, snapshot.AsStrings());

        var at = job.DeletedAtUtc ?? job.LastStateChangeUtc;
        var dropped = 0;
        if (at is { } cancelledAt)
        {
            var cancelledAtMs = new DateTimeOffset(DateTime.SpecifyKind(cancelledAt, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds();
            var kept = snapshot.Lines.TakeWhile(l => l.T <= cancelledAtMs).Count();
            dropped = snapshot.Lines.Count - kept;
            snapshot.Lines.RemoveRange(kept, dropped);
        }

        var later = dropped switch
        {
            0 => "",
            1 => " (the line the run wrote after the cancel is not shown)",
            _ => $" (the {dropped} lines the run wrote after the cancel are not shown)"
        };
        return (snapshot.Cursor - dropped + 1,
            [.. snapshot.AsStrings(), $"[{at:HH:mm:ss}] Cancelled by {cancelledBy}{later}"]);
    }

    // The files the task waits for, when it is a succeeded build whose entry waits for them; the authorizer granted the
    // access, which the resolver remembers for the request
    private async Task<IReadOnlyList<string>?> MissingFilesOfAsync(JobIndex job, string orgSlug, string dsSlug,
        CancellationToken ct)
    {
        if (!BuildTaskWaits.CanWait(job))
            return null;

        var dataset = await _authorizer.ResolveDatasetAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct);
        return _waits.Find([job], () => dataset.Ddb).MissingFilesOf(job.JobId);
    }

    /// <summary>The log lines of a task beyond the caller's cursor.</summary>
    public async Task<TaskLogDto> GetLogAsync(string orgSlug, string dsSlug, string id, long since,
        CancellationToken ct = default)
    {
        var job = await _authorizer.LoadToReadAsync(orgSlug, dsSlug, id, ct);

        var snapshot = LogTailSnapshot.Parse(job.LogTailJson);
        var (cursor, allLines) = LogOf(job, await CancelledByAsync(job, ct));

        // Return only lines beyond the caller's cursor. The ring buffer cursor is a
        // monotonic count; the available tail starts at (cursor - lines.Count).
        var tailStart = cursor - allLines.Count;
        var skip = since > tailStart ? (int)(since - tailStart) : 0;
        skip = Math.Clamp(skip, 0, allLines.Count);
        var lines = allLines.Skip(skip).ToArray();

        return new TaskLogDto(cursor, lines, snapshot.TruncatedFromTail);
    }

    /// <summary>The file a succeeded task produced.</summary>
    public async Task<TaskArtifactFile> GetResultAsync(string orgSlug, string dsSlug, string id,
        CancellationToken ct = default)
    {
        var job = await _authorizer.LoadToReadAsync(orgSlug, dsSlug, id, ct);

        if (job.CurrentState != "Succeeded" || job.ArtifactSizeBytes is null)
            throw new NotFoundException("Task has no downloadable result");

        var file = _artifacts.Resolve(id);
        if (file is null)
            throw new NotFoundException("Artifact no longer available (expired or cleaned up)");

        var etag = string.IsNullOrEmpty(job.ArtifactSha256) ? null : $"\"{job.ArtifactSha256}\"";
        return new TaskArtifactFile(file, Path.GetFileName(file),
            MimeMapping.MimeUtility.GetMimeMapping(file), etag);
    }

    private async Task<ListedTask[]> ListedAsync(JobIndex[] rows, TasksWaitingForFiles waits, CancellationToken ct)
    {
        var names = await NamesOfAsync(rows.Select(j => j.CancelledBy), ct);
        // A build that waits its turn says which build of the dataset it waits behind, only while every worker of its
        // queue runs a job (BuildTurns); the Hub shows the text and does not compute the position
        var ahead = _turns.Of(rows);
        return [.. rows.Select(j => new ListedTask(j.UserId,
            WaitingBehind(ToSummary(j, waits.MissingFilesOf(j.JobId), names), ahead(j)),
            TaskWriteRecord.IsCommitted(j.WriteRecordJson), j.NodeHost, j.NodeSource))];
    }

    /// <summary>
    /// The row of an enqueued build with the phase message "Waiting behind &lt;path&gt;" of the build
    /// <paramref name="ahead"/> it waits behind (the message of another phase is kept); the other rows, and a build that
    /// waits behind no build (null), as they are: their state says they are queued.
    /// </summary>
    internal static TaskSummaryDto WaitingBehind(TaskSummaryDto row, JobIndex? ahead) =>
        row is { ToolId: "build", State: "Enqueued", PhaseMessage: null or "" } && ahead is { Path: { } path }
        && ahead.JobId != row.TaskId
            ? row with { PhaseMessage = $"Waiting behind {path}" }
            : row;

    private TaskSummaryDto ToSummary(JobIndex j, IReadOnlyList<string>? missingFiles,
        IReadOnlyDictionary<string, string> names) => new(
        j.JobId, j.ToolId, j.ToolVersion, j.CurrentState, j.ProgressPercent, j.PhaseMessage,
        j.CreatedAtUtc, j.ProcessingAtUtc, TaskJobHelpers.FinishedAt(j), j.Path, j.ParentJobId,
        j.WorkflowExecutionId, j.ErrorType, j.ErrorMessage, TaskJobHelpers.ArtifactExpiresAt(j, _settings.ArtifactTtlHours),
        DdbJobDescriptor.IsBackgroundRebuildDisplay(j.MethodDisplay), missingFiles != null, missingFiles,
        IsCancellable(j), j.TargetLabel, [], j.WaitingForNode,
        j.CancelledBy is null ? null : names.GetValueOrDefault(j.CancelledBy, j.CancelledBy), j.NodeLabel);

    /// <summary>Whether a cancel of the task is accepted: it has not ended, and has not committed its result (FR-XC-27).</summary>
    internal static bool IsCancellable(JobIndex j) =>
        !TaskStateCatalog.IsTerminal(j.CurrentState) && !TaskWriteRecord.IsCommitted(j.WriteRecordJson);

    private TaskArtifactDto? BuildArtifactDto(JobIndex j, string orgSlug, string dsSlug) =>
        j.CurrentState == "Succeeded" && j.ArtifactSizeBytes is { } size
            ? new TaskArtifactDto(size, j.ArtifactSha256, $"/orgs/{orgSlug}/ds/{dsSlug}/tasks/{j.JobId}/result",
                TaskJobHelpers.ArtifactExpiresAt(j, _settings.ArtifactTtlHours))
            : null;
}
