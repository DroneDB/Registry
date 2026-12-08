using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Attributes;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// Tasks of a dataset: the tools, submitting a task, the list, the state, the log and the result of a task.
/// </summary>
/// <remarks>
/// All routes live under <c>/orgs/{org}/ds/{ds}/tasks</c>. Authorization combines dataset access
/// with per-task ownership.
/// </remarks>
[ApiController]
[Route(RoutesHelper.DatasetPrefix + "/tasks")]
[Produces("application/json")]
public class TasksController : ControllerBaseEx
{
    private readonly ITasksManager _tasksManager;

    public TasksController(ITasksManager tasksManager)
    {
        _tasksManager = tasksManager;
    }

    // ---- GET /tasks/tools -------------------------------------------------

    /// <summary>The tools that can run on the dataset, with their parameters.</summary>
    [HttpGet("tools", Name = nameof(TasksController) + "." + nameof(GetTools))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<TaskToolDto[]>> GetTools([FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug, CancellationToken ct)
        => await _tasksManager.GetToolsAsync(orgSlug, dsSlug, ct: ct);

    // ---- POST /tasks ------------------------------------------------------

    /// <summary>Submits a task.</summary>
    /// <remarks>202 with the task when it is queued; 200 with the existing task when the same request is already queued or running.</remarks>
    [HttpPost(Name = nameof(TasksController) + "." + nameof(Submit))]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SubmitTaskResponseDto>> Submit(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromBody] SubmitTaskRequestDto body, CancellationToken ct)
    {
        var response = await _tasksManager.SubmitAsync(orgSlug, dsSlug, body, ct);

        // Dedup hit returns 200; fresh enqueue returns 202.
        return response.Deduplicated ? response : Accepted(response.StatusUrl, response);
    }

    // ---- GET /tasks -------------------------------------------------------

    /// <summary>Lists the tasks of the dataset, one page at a time.</summary>
    /// <remarks>The answer has an entity tag: a request with <c>If-None-Match</c> gets 304 when the page did not change.</remarks>
    [AllowWhileDatasetBusy]
    [HttpGet(Name = nameof(TasksController) + "." + nameof(List))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public async Task<IActionResult> List(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromQuery] string? toolId, [FromQuery] string? state,
        [FromQuery] int skip = 0, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        var page = await _tasksManager.ListPageAsync(orgSlug, dsSlug, toolId, state, skip, take, ct);

        // Polling clients send the tag they have: an unchanged list costs a 304, not the list
        return OkUnlessNotModified(page.Items, page.ETag, "private, no-cache");
    }

    // ---- GET /tasks/events ------------------------------------------------

    /// <summary>Seconds between keep-alive comments of the task event stream (the API reference of <see cref="Events"/> says 25).</summary>
    public const int EventStreamHeartbeatSeconds = 25;

    /// <summary>
    /// Server-sent events of the dataset's task list.
    /// </summary>
    /// <remarks>
    /// A <c>tasks</c> event is sent whenever the dataset's task list changes.
    /// The Hub refreshes the list (a conditional GET) on each event instead of polling. A comment
    /// line is sent every 25 seconds so proxies keep the
    /// connection open; <c>X-Accel-Buffering: no</c> keeps nginx from buffering the stream.
    /// </remarks>
    [AllowWhileDatasetBusy]
    [HttpGet("events", Name = nameof(TasksController) + "." + nameof(Events))]
    [Produces("text/event-stream")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task Events([FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        CancellationToken ct)
    {
        var changed = System.Threading.Channels.Channel.CreateBounded<bool>(
            new System.Threading.Channels.BoundedChannelOptions(1)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite
            });
        using var subscription = await _tasksManager.SubscribeAsync(orgSlug, dsSlug, () => changed.Writer.TryWrite(true));

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        // Reconnect after 5 s if the stream drops
        await Response.WriteAsync("retry: 5000\n\n", ct);
        await Response.Body.FlushAsync(ct);

        var id = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(EventStreamHeartbeatSeconds));
                bool hasChange;
                try
                {
                    hasChange = await changed.Reader.WaitToReadAsync(heartbeat.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    hasChange = false;
                }

                if (hasChange && changed.Reader.TryRead(out _))
                    await Response.WriteAsync($"id: {++id}\nevent: tasks\ndata: {{}}\n\n", ct);
                else
                    await Response.WriteAsync(": ping\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went away
        }
    }

    // ---- POST /tasks/clear ------------------------------------------------

    /// <summary>Removes the ended tasks of the dataset (of one tool with toolId) and their files.</summary>
    [HttpPost("clear", Name = nameof(TasksController) + "." + nameof(Clear))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<TasksClearedDto>> Clear(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromQuery] string? toolId, CancellationToken ct)
        => new TasksClearedDto(await _tasksManager.ClearAsync(orgSlug, dsSlug, toolId, ct));

    // ---- GET /tasks/{id} --------------------------------------------------

    /// <summary>The state of a task.</summary>
    [AllowWhileDatasetBusy]
    [HttpGet("{id}", Name = nameof(TasksController) + "." + nameof(GetStatus))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskStatusDto>> GetStatus(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, CancellationToken ct)
        => await _tasksManager.GetStatusAsync(orgSlug, dsSlug, id, ct);

    // ---- GET /tasks/{id}/log ----------------------------------------------

    /// <summary>The log of a task: the lines after the cursor since (0: the whole available tail).</summary>
    [AllowWhileDatasetBusy]
    [HttpGet("{id}/log", Name = nameof(TasksController) + "." + nameof(GetLog))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<TaskLogDto>> GetLog(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, [FromQuery] long since = 0, CancellationToken ct = default)
        => await _tasksManager.GetLogAsync(orgSlug, dsSlug, id, since, ct);

    // ---- GET /tasks/{id}/result -------------------------------------------

    /// <summary>Downloads the result file of a task.</summary>
    [AllowWhileDatasetBusy]
    [HttpGet("{id}/result", Name = nameof(TasksController) + "." + nameof(GetResult))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetResult(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, CancellationToken ct)
    {
        var artifact = await _tasksManager.GetResultAsync(orgSlug, dsSlug, id, ct);
        return ValidatedPhysicalFile(artifact.FilePath, artifact.ContentType, artifact.ETag, artifact.FileName);
    }

    // ---- DELETE /tasks/{id} -----------------------------------------------

    /// <summary>
    /// Cancels a queued, waiting or running task. A task that has published its result (a rescan that has scanned its
    /// index) is refused with 409.
    /// </summary>
    [AllowWhileDatasetBusy]
    [HttpDelete("{id}", Name = nameof(TasksController) + "." + nameof(Cancel))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeletedDto>> Cancel(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, CancellationToken ct)
        => new DeletedDto(await _tasksManager.CancelAsync(orgSlug, dsSlug, id, ct));

    // ---- POST /tasks/{id}/retry -------------------------------------------

    /// <summary>Retries a failed task.</summary>
    /// <remarks>The retry runs the submit checks again.</remarks>
    [HttpPost("{id}/retry", Name = nameof(TasksController) + "." + nameof(Retry))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TaskRequeuedDto>> Retry(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, CancellationToken ct)
        => new TaskRequeuedDto(await _tasksManager.RetryAsync(orgSlug, dsSlug, id, ct));

    // ---- POST /tasks/{id}/delete -----------------------------------------

    /// <summary>Removes an ended task and its files.</summary>
    [HttpPost("{id}/delete", Name = nameof(TasksController) + "." + nameof(Delete))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeletedDto>> Delete(
        [FromRoute, Required] string orgSlug, [FromRoute, Required] string dsSlug,
        [FromRoute, Required] string id, CancellationToken ct)
        => new DeletedDto(await _tasksManager.DeleteAsync(orgSlug, dsSlug, id, ct));
}