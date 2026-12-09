using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Managers;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Services.Ports;
using Registry.Web.Models;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>Loads a task of a dataset for a caller who may touch it (out of <c>TasksManager</c>).</summary>
public sealed class TaskAuthorizer
{
    private readonly IDatasetAccessResolver _access;
    private readonly IJobIndexQuery _query;
    private readonly IAuthManager _authManager;
    private readonly IHeavyToolRegistry? _tools;

    public TaskAuthorizer(IDatasetAccessResolver access, IJobIndexQuery query, IAuthManager authManager,
        IHeavyToolRegistry? tools = null)
    {
        _access = access;
        _query = query;
        _authManager = authManager;
        _tools = tools;
    }

    /// <summary>The ids of the tools that need only read access to the dataset (<see cref="IHeavyTool.RequiredAccess"/>).</summary>
    public IReadOnlySet<string> ReadTools =>
        _tools is null
            ? new HashSet<string>()
            : _tools.All.Where(t => t.RequiredAccess == HeavyToolPermission.Read).Select(t => t.Id).ToHashSet();

    /// <summary>
    /// The ids of the tools whose failed tasks are retried after their commit
    /// (<see cref="IHeavyTool.RunsAgainAfterItsCommit"/>), for the actions of the task rows.
    /// </summary>
    public IReadOnlySet<string> ToolsRunningAgainAfterCommit =>
        _tools is null
            ? new HashSet<string>()
            : _tools.All.Where(t => t.RunsAgainAfterItsCommit).Select(t => t.Id).ToHashSet();

    /// <summary>Whether a failed task of <paramref name="toolId"/> is retried after its commit
    /// (<see cref="IHeavyTool.RunsAgainAfterItsCommit"/>).</summary>
    public bool RunsAgainAfterItsCommit(string? toolId) => _tools.RunsAgainAfterItsCommit(toolId);

    /// <summary>
    /// The dataset of the tasks, once the caller's <paramref name="access"/> to it is checked: the dataset side of the
    /// authorization of the tasks, for what reads or changes the tasks of a dataset without loading one of them. Only for
    /// an access that is no row of the permission matrix (a change of the tasks); a read takes the row.
    /// </summary>
    /// <exception cref="NotFoundException">The dataset does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller does not have that access to the dataset.</exception>
    public Task<DatasetAccess> ResolveDatasetAsync(string orgSlug, string dsSlug, AccessType access,
        CancellationToken ct) =>
        _access.ResolveAsync(orgSlug, dsSlug, access, ct: ct);

    /// <summary>
    /// The dataset of the tasks, once the caller may do <paramref name="action"/> to it (a row of the permission matrix
    /// of the dataset scope). A read of the tasks is <see cref="ResolveTasksAsync"/>.
    /// </summary>
    /// <exception cref="NotFoundException">The dataset does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller may not do the action.</exception>
    public Task<DatasetAccess> ResolveDatasetAsync(string orgSlug, string dsSlug, PermissionAction action,
        CancellationToken ct) =>
        _access.ResolveAsync(orgSlug, dsSlug, action, ct: ct);

    /// <summary>
    /// The dataset whose tasks the caller reads (their list, the stream of their changes), once the caller may read the
    /// dataset (<see cref="PermissionMatrix.DatasetRead"/>: a missing dataset is a 404, a private one refused as any read)
    /// and its tasks (<see cref="PermissionMatrix.TaskRead"/>: a member of its organization, its owner or a server
    /// administrator; a visitor is refused with 401, a signed-in user who is not a member with 403).
    /// </summary>
    /// <exception cref="NotFoundException">The dataset does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller may not read the dataset or its tasks.</exception>
    public async Task<DatasetAccess> ResolveTasksAsync(string orgSlug, string dsSlug, CancellationToken ct)
    {
        var dataset = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);
        await EnsureMayReadTasksAsync(orgSlug, ct);
        return dataset;
    }

    private async Task EnsureMayReadTasksAsync(string orgSlug, CancellationToken ct) =>
        await _access.ResolveOrganizationAsync(orgSlug, PermissionMatrix.TaskRead, ct: ct);

    /// <summary>
    /// The delete check of a task that deletes sources (<see cref="TaskSourceDeletion"/>), for the request it was
    /// submitted with: the rule the submit applies, asked again when the task runs again.
    /// </summary>
    /// <exception cref="ForbiddenException">The caller may not delete the dataset's files.</exception>
    public Task EnsureMayDeleteSourcesAsync(HeavyToolRequest request, CancellationToken ct) =>
        TaskSourceDeletion.EnsureAllowedAsync(_access, _tools?.Resolve(request.ToolId, request.Version), request, ct);

    /// <summary>
    /// Resolves a task after checking dataset access and per-task ownership: the task's owner, the dataset's
    /// owner or an admin, or anybody for a system task.
    /// </summary>
    /// <exception cref="NotFoundException">The dataset or the task does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller owns neither the task nor the dataset.</exception>
    public async Task<JobIndex> LoadAsync(string orgSlug, string dsSlug, string id, AccessType access,
        CancellationToken ct)
    {
        var ds = (await _access.ResolveAsync(orgSlug, dsSlug, access, ct: ct)).Dataset;
        var job = await FindAsync(orgSlug, dsSlug, id, ct);
        await EnsureMayTouchAsync(job, ds, await CurrentUserIdAsync());
        return job;
    }

    /// <summary>
    /// Resolves a task to read (its status, its log, its result). The caller who started it reads it: a signed-in user
    /// the task of its own, an anonymous caller a task of no user of a tool that needs only read access (what an
    /// anonymous run of an export is). Any other task is read by the members of the organization
    /// (<see cref="PermissionMatrix.TaskRead"/>: 401 for a visitor, 403 for a signed-in user who is not a member), by the
    /// rule of <see cref="LoadAsync(string, string, string, AccessType, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="NotFoundException">The dataset or the task does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller may not read the tasks of the dataset, or owns neither the task
    /// nor the dataset.</exception>
    public async Task<JobIndex> LoadToReadAsync(string orgSlug, string dsSlug, string id, CancellationToken ct)
    {
        var ds = (await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct)).Dataset;
        var job = await FindAsync(orgSlug, dsSlug, id, ct);
        var userId = await CurrentUserIdAsync();
        if (StartedBy(job, userId))
            return job;

        await EnsureMayReadTasksAsync(orgSlug, ct);
        await EnsureMayTouchAsync(job, ds, userId);
        return job;
    }

    // A missing/unknown dataset surfaces as an unhandled exception; the global classifier maps it to a 404
    private async Task<JobIndex> FindAsync(string orgSlug, string dsSlug, string id, CancellationToken ct) =>
        await _query.GetByJobIdAsync(orgSlug, dsSlug, id, ct) ?? throw new NotFoundException("Task not found");

    // Whether the caller started the task: its user, or for an anonymous caller a task of no user of a read tool
    private bool StartedBy(JobIndex job, string? userId) =>
        userId is not null
            ? job.UserId == userId
            : job.UserId is null && job.ToolId is not null && ReadTools.Contains(job.ToolId);

    // Ownership: the task's owner, the dataset's owner or an admin, or anybody for a system task
    private async Task EnsureMayTouchAsync(JobIndex job, Dataset ds, string? userId)
    {
        var mayTouch = job.UserId is null
                       || (userId is not null && job.UserId == userId)
                       || await _authManager.IsOwnerOrAdmin(ds);
        if (!mayTouch)
            throw new ForbiddenException(NotYoursMessage, noRetry: false);
    }

    /// <summary>
    /// Resolves a task to cancel. A caller with write access to the dataset cancels as
    /// <see cref="LoadAsync(string, string, string, AccessType, CancellationToken)"/> allows
    /// with <see cref="AccessType.Write"/>. A caller without it cancels only a task it started of a tool that needs only
    /// read access (a contour run, a raster export: NFR-001, FR-XC-15); anything else is refused as before, by the write
    /// check.
    /// </summary>
    /// <exception cref="NotFoundException">The dataset or the task does not exist.</exception>
    /// <exception cref="ForbiddenException">The caller may not cancel the task.</exception>
    public async Task<JobIndex> LoadToCancelAsync(string orgSlug, string dsSlug, string id, CancellationToken ct)
    {
        var ds = (await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct)).Dataset;
        if (!await _authManager.RequestAccess(ds, AccessType.Write))
        {
            var job = await _query.GetByJobIdAsync(orgSlug, dsSlug, id, ct);
            var user = await _authManager.GetCurrentUser();
            if (job is not null && new TaskCaller(user?.Id, false, false, ReadTools).OwnsReadTask(job.UserId, job.ToolId))
                return job;
        }

        return await LoadAsync(orgSlug, dsSlug, id, AccessType.Write, ct);
    }

    /// <summary>Why a caller cannot touch a task of somebody else (D-033).</summary>
    public const string NotYoursMessage =
        "Only the user who started this task, the owner of the dataset or an administrator can do this.";

    /// <summary>
    /// Who reads the tasks of <paramref name="ds"/>, which the caller already resolved: the user, whether they own the
    /// dataset (or are an admin) and whether they may write to it. The actions of each task follow from it
    /// (<see cref="TaskCaller.ActionsOn"/>), by the rule of <see cref="LoadAsync(string, string, string, AccessType, CancellationToken)"/>.
    /// </summary>
    public async Task<TaskCaller> CallerAsync(Dataset ds)
    {
        var user = await _authManager.GetCurrentUser();
        var ownsDataset = await _authManager.IsOwnerOrAdmin(ds);
        var canWrite = await _authManager.RequestAccess(ds, AccessType.Write);
        return new TaskCaller(user?.Id, ownsDataset, canWrite, ReadTools, ToolsRunningAgainAfterCommit);
    }

    /// <summary>The id of the current user, or null for an anonymous caller.</summary>
    public async Task<string?> CurrentUserIdAsync() => (await _authManager.GetCurrentUser())?.Id;
}
