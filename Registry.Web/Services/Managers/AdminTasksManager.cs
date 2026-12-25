using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Managers;

/// <summary>
/// Admin-only manager backing the global tasks dashboard. Reuses the
/// existing JobIndex query layer and resolves task owner identities across the
/// Identity DbContext (no cross-context SQL join).
/// </summary>
public sealed class AdminTasksManager
{
    private readonly IJobIndexQuery _query;
    private readonly IJobIndexWriter _writer;
    private readonly UserManager<User> _userManager;
    private readonly int _artifactTtlHours;
    private readonly TaskArtifactStore _artifacts;
    private readonly BuildTaskWaits _waits;
    private readonly TaskAuthorizer _authorizer;

    /// <summary>Initializes a new instance of the <see cref="AdminTasksManager"/> class.</summary>
    /// <param name="query">Reads the job index.</param>
    /// <param name="writer">Deletes the ended tasks of the job index.</param>
    /// <param name="userManager">Resolves the names of the users of the tasks.</param>
    /// <param name="platformSettings">The time the result of a task is kept.</param>
    /// <param name="artifacts">The files the tasks produced, deleted with a task.</param>
    /// <param name="waits">The build tasks whose entry waits for files.</param>
    /// <param name="authorizer">The actions of a task row (<see cref="TaskCaller.ActionsOn"/>), with the tools whose
    /// failed tasks are retried after their commit, as in the task lists of a dataset.</param>
    public AdminTasksManager(
        IJobIndexQuery query,
        IJobIndexWriter writer,
        UserManager<User> userManager,
        IOptions<ProcessingPlatformSettings> platformSettings,
        TaskArtifactStore artifacts,
        BuildTaskWaits waits,
        TaskAuthorizer authorizer)
    {
        _query = query;
        _writer = writer;
        _userManager = userManager;
        _artifactTtlHours = platformSettings.Value.ArtifactTtlHours;
        _artifacts = artifacts;
        _waits = waits;
        _authorizer = authorizer;
    }

    /// <summary>
    /// Deletes a single terminal (Succeeded/Failed/Deleted) job from the JobIndex table
    /// and purges any associated artifacts. Admin-only.
    /// </summary>
    public async Task<bool> DeleteTaskAsync(string jobId, CancellationToken ct = default)
    {
        // Writer performs the direct lookup and terminal-state check
        var (deleted, _, _) = await _writer.DeleteTerminalJobByIdAsync(jobId, ct);
        if (!deleted)
            return false;

        // Best-effort artifact cleanup
        _artifacts.Delete(jobId);

        return true;
    }

    /// <summary>The wire names of the sortable columns of the list (FR-PRC-28), the whitelist of <c>sortField</c>.</summary>
    private static readonly (string Name, JobIndexSortField Field)[] SortFields =
    [
        ("createdAt", JobIndexSortField.CreatedAt),
        ("state", JobIndexSortField.State),
        ("toolId", JobIndexSortField.ToolId)
    ];

    /// <summary>
    /// Lists the tasks of every dataset that <paramref name="where"/> takes, one page at a time.
    /// <paramref name="sortField"/> is one of
    /// <c>createdAt</c> (default), <c>state</c>, <c>toolId</c>; <paramref name="sortOrder"/> is <c>asc</c> or
    /// <c>desc</c> (default); an empty value is the default, any other value is a 400 that names the field.
    /// </summary>
    public async Task<AdminTaskListDto> ListAsync(JobTaskFilter where,
        int skip, int take, string? sortField = null, string? sortOrder = null, CancellationToken ct = default)
    {
        var field = ParseSortField(sortField);
        var order = ParseSortOrder(sortOrder);

        take = Math.Clamp(take, 1, 200);
        skip = Math.Max(0, skip);

        var filter = new JobIndexGlobalQueryFilter(where, skip, take, field, order);

        // Sequential: both queries share the same (non-thread-safe) RegistryContext.
        var rows = await _query.QueryGlobalAsync(filter, ct);
        var total = await _query.CountGlobalAsync(where, ct);

        var ownerNames = await ResolveOwnerNamesAsync(rows, ct);
        var waits = await _waits.FindAsync(rows, ct);

        // An admin may do with every task what its state allows: the caller of the task lists of a dataset who owns
        // the dataset and may write to it, so a row offers the actions of the same rule (a failed rescan whose scan
        // was committed is retried, as there)
        var admin = new TaskCaller(UserId: null, OwnsDataset: true, CanWrite: true,
            ToolsRunningAgainAfterCommit: _authorizer.ToolsRunningAgainAfterCommit);

        var items = rows.Select(j => ToSummary(j, admin, ownerNames, waits.MissingFilesOf(j.JobId))).ToArray();
        return new AdminTaskListDto(items, total, skip, take);
    }

    private static JobIndexSortField ParseSortField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return JobIndexSortField.CreatedAt;

        foreach (var (name, field) in SortFields)
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
                return field;

        var allowed = string.Join(", ", SortFields.Select(f => f.Name));
        throw FieldRefusal("sortField", $"'{value}' is not a sortable column. Use one of: {allowed}.");
    }

    private static JobIndexSortOrder ParseSortOrder(string? value)
    {
        if (string.IsNullOrEmpty(value)) return JobIndexSortOrder.Descending;
        if (string.Equals(value, "asc", StringComparison.OrdinalIgnoreCase)) return JobIndexSortOrder.Ascending;
        if (string.Equals(value, "desc", StringComparison.OrdinalIgnoreCase)) return JobIndexSortOrder.Descending;

        throw FieldRefusal("sortOrder", $"'{value}' is not a sort order. Use one of: asc, desc.");
    }

    private static BadRequestException FieldRefusal(string field, string message) =>
        new(message) { FieldErrors = new Dictionary<string, string[]> { [field] = [message] } };

    /// <summary>
    /// Batch-resolves userId → userName for the current page: the owners and the users who cancelled a task (D-038). JobIndex lives in
    /// RegistryContext while users live in the Identity DbContext, so we collect the
    /// distinct ids and look them up via the Identity store (no cross-context join).
    /// </summary>
    private async Task<Dictionary<string, string>> ResolveOwnerNamesAsync(
        IReadOnlyCollection<JobIndex> rows, CancellationToken ct)
    {
        var ids = rows
            .SelectMany(r => new[] { r.UserId, r.CancelledBy })
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct()
            .ToArray();

        var map = new Dictionary<string, string>();
        if (ids.Length == 0) return map;

        var users = await _userManager.Users
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName })
            .ToArrayAsync(ct);

        foreach (var u in users)
            map[u.Id] = u.UserName ?? u.Id;

        return map;
    }

    private AdminTaskSummaryDto ToSummary(JobIndex j, TaskCaller admin, Dictionary<string, string> ownerNames,
        IReadOnlyList<string>? missingFiles)
    {
        string? owner = null;
        if (!string.IsNullOrEmpty(j.UserId) && ownerNames.TryGetValue(j.UserId, out var name))
            owner = name;

        string? cancelledBy = null;
        if (j.CancelledBy is not null)
            cancelledBy = ownerNames.GetValueOrDefault(j.CancelledBy, j.CancelledBy);

        return new AdminTaskSummaryDto(
            j.JobId, j.OrgSlug, j.DsSlug, j.ToolId, j.ToolVersion, j.CurrentState,
            j.ProgressPercent, j.PhaseMessage, j.CreatedAtUtc, j.ProcessingAtUtc, TaskJobHelpers.FinishedAt(j),
            j.Path, j.UserId, owner, j.ErrorType, j.ErrorMessage, TaskJobHelpers.ArtifactExpiresAt(j, _artifactTtlHours),
            missingFiles != null, missingFiles, j.TargetLabel,
            admin.ActionsOn(j.CurrentState, j.UserId, TaskWriteRecord.IsCommitted(j.WriteRecordJson), j.ToolId, j.NodeSource),
            j.WaitingForNode, cancelledBy, j.Queue, j.AttemptCount, j.NodeId, j.NodeLabel);
    }
}
