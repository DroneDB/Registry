using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>
/// The one rule of a task that deletes files of its dataset when its request asks for it (the archive it extracted, the
/// bands it merged): it needs the right to delete there, as a delete of those files does. Submitting the task and running
/// a failed one again both ask it; without the parameter that names sources the task stays a write.
/// </summary>
internal static class TaskSourceDeletion
{
    /// <summary>
    /// Refuses (403) a caller who may not delete the dataset's files when <paramref name="tool"/> deletes sources
    /// for <paramref name="request"/>; nothing for a request that deletes none, or a tool that is not there.
    /// </summary>
    /// <exception cref="Registry.Web.Exceptions.ForbiddenException">The caller may write the dataset, not delete in it.</exception>
    public static async Task EnsureAllowedAsync(IDatasetAccessResolver access, IHeavyTool? tool,
        HeavyToolRequest request, CancellationToken ct)
    {
        if (tool is not null && tool.SourcesDeletedAfterCommit(request).Count > 0)
            await access.ResolveAsync(request.OrgSlug, request.DsSlug, PermissionMatrix.EntryDelete, ct: ct);
    }
}
