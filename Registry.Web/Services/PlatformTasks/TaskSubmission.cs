using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;
using Registry.Web.Models;

namespace Registry.Web.Services.PlatformTasks;

/// <summary>The tool catalog of a dataset and the submission of a tool run (out of <c>TasksManager</c>).</summary>
public sealed class TaskSubmission
{
    private readonly IHeavyToolRegistry _registry;
    private readonly IHeavyToolGating _gating;
    private readonly IDatasetAccessResolver _access;
    private readonly CurrentUserTaskSubmitter _submitter;

    public TaskSubmission(IHeavyToolRegistry registry, IHeavyToolGating gating, IDatasetAccessResolver access,
        CurrentUserTaskSubmitter submitter)
    {
        _registry = registry;
        _gating = gating;
        _access = access;
        _submitter = submitter;
    }

    /// <summary>The tools available for the dataset, with the per-organization feature gating applied (read access).</summary>
    public async Task<TaskToolDto[]> GetToolsAsync(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);

        return await Task.WhenAll(_registry.All.Select(async t =>
        {
            var st = await _gating.EvaluateAsync(t.Id, orgSlug);
            return new TaskToolDto(t.Id, t.Version, t.Title,
                t.RequiredAccess.ToString(), t.ProducesArtifact, t.InputSchema.RootElement,
                st.Hidden, st.Disabled, st.DisabledMessage);
        }));
    }

    /// <summary>
    /// The dataset, once the current user may run <paramref name="tool"/> on it: what a submit asks, and what a preview
    /// of one asks too.
    /// </summary>
    /// <exception cref="ForbiddenException">The user lacks the access, or the tool is not available to them.</exception>
    public async Task<DatasetAccess> AuthorizeAsync(string orgSlug, string dsSlug, IHeavyTool tool,
        CancellationToken ct = default)
    {
        // The access to the dataset first: a refusal of the caller (the end of the session of a deactivated account
        // among them) comes before what the tool allows, so a client always learns that its session has ended. A tool
        // that is the surface of a row of the permission matrix takes the row's capability
        var requiredAccess = tool.RequiredAccess == HeavyToolPermission.Write ? AccessType.Write : AccessType.Read;
        var dataset = tool.SubmitAction is { } action
            ? await _access.ResolveAsync(orgSlug, dsSlug, action, ct: ct)
            : await _access.ResolveAsync(orgSlug, dsSlug, requiredAccess, ct: ct);

        // Feature gating: reject hidden/disabled tools (or role/org-denied) server-side,
        // independent of the client UI.
        var gatingState = await _gating.EvaluateAsync(tool.Id, orgSlug);
        if (!gatingState.Allowed)
            throw new ForbiddenException(
                gatingState.DisabledMessage ?? $"Tool '{tool.Id}' is not available.", noRetry: true);

        return dataset;
    }

    /// <summary>Validates and enqueues a tool run, deduplicating against an equivalent in-flight task.</summary>
    public async Task<SubmitTaskResponseDto> SubmitAsync(string orgSlug, string dsSlug, SubmitTaskRequestDto body,
        CancellationToken ct = default)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.ToolId))
            throw new BadRequestException("toolId is required");

        var tool = _registry.Resolve(body.ToolId, body.Version);
        if (tool is null)
            throw new BadRequestException($"Tool '{body.ToolId}' is not available");

        await AuthorizeAsync(orgSlug, dsSlug, tool, ct);

        // A task without parameters takes an empty object
        var paramsElement = body.Params ?? JsonSerializer.SerializeToElement(new { });

        // A task that deletes files of the dataset when the request asks for it (the archive it extracted, the bands it
        // merged) needs the right to delete there, as a delete of those files does: refused here, nothing is queued for
        // a user who could not delete them by hand. Without that parameter the task stays a write
        var request = new HeavyToolRequest(tool.Id, tool.Version, orgSlug, dsSlug, body.Path, paramsElement);
        await TaskSourceDeletion.EnsureAllowedAsync(_access, tool, request, ct);

        var result = await _submitter.SubmitAsync(orgSlug, dsSlug, tool.Id, tool.Version, body.Path, paramsElement,
            body.Force, ct: ct);

        var baseUrl = $"/orgs/{orgSlug}/ds/{dsSlug}/tasks/{result.TaskId}";
        return new SubmitTaskResponseDto(
            result.TaskId, result.ToolId, result.Version, result.Deduplicated,
            baseUrl, baseUrl + "/result", result.EstimatedOutputBytes);
    }
}
