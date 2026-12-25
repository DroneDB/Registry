using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Controllers;

/// <summary>
/// The jobs console (admin): the live picture of the jobs and the figures about the queues, tools, hosts and storage.
/// </summary>
[Authorize]
[ApiController]
[Route(RoutesHelper.SystemRadix + "/jobs")]
[Produces("application/json")]
public class JobsConsoleController(JobsSnapshotPublisher publisher, JobQueuesService queues, JobMetricsService metrics,
    JobServersService servers, JobsStorageService storage) : ControllerBaseEx
{
    /// <summary>The live picture of the jobs.</summary>
    [HttpGet("overview", Name = nameof(JobsConsoleController) + "." + nameof(Overview))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobsSnapshotDto>> Overview(CancellationToken ct) =>
        await publisher.CurrentAsync(ct);

    /// <summary>The live picture of the jobs, sent again and again as server-sent events.</summary>
    /// <remarks>
    /// Each <c>snapshot</c> event carries the whole picture, so a client that reconnects has nothing to catch up. The
    /// last picture is sent at once when it is fresh. A comment line is sent every 25 seconds so proxies keep the
    /// connection open. The stream ends when the server stops.
    /// </remarks>
    [HttpGet("events", Name = nameof(JobsConsoleController) + "." + nameof(Events))]
    [Authorize(Policy = Policies.Admin)]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task Events([FromServices] IHostApplicationLifetime lifetime, CancellationToken ct)
    {
        using var subscription = publisher.Subscribe();

        await ServerSentEvents.WriteAsync(Response, subscription.Events,
            TimeSpan.FromSeconds(TasksController.EventStreamHeartbeatSeconds),
            TasksController.EventStreamReconnectDelay, ct, lifetime.ApplicationStopping);
    }

    /// <summary>The use of the task slots, and the figures per queue.</summary>
    [HttpGet("queues", Name = nameof(JobsConsoleController) + "." + nameof(Queues))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobQueuesDto>> Queues(CancellationToken ct) => await queues.GetAsync(ct);

    /// <summary>The tasks that succeeded and failed in each time bucket of a range.</summary>
    /// <param name="range"><c>60m</c>, <c>24h</c> (default), <c>7d</c> or <c>30d</c>.</param>
    /// <param name="bucket">Empty, or the width of the buckets of the range in seconds.</param>
    /// <param name="group"><c>kind</c> (default), <c>queue</c> or <c>tool</c>.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("metrics", Name = nameof(JobsConsoleController) + "." + nameof(Metrics))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobMetricsDto>> Metrics([FromQuery] string? range, [FromQuery] string? bucket,
        [FromQuery] string? group, CancellationToken ct) => await metrics.SeriesAsync(range, bucket, group, ct);

    /// <summary>Failing tools, busiest organizations and users and figures per tool of the last 24 hours.</summary>
    [HttpGet("metrics/top", Name = nameof(JobsConsoleController) + "." + nameof(Top))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobMetricsTopDto>> Top(CancellationToken ct) => await metrics.TopAsync(ct);

    /// <summary>The processing budget of this host, what each job host reports and the NodeODX processing nodes.</summary>
    [HttpGet("servers", Name = nameof(JobsConsoleController) + "." + nameof(Servers))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobServersDto>> Servers(CancellationToken ct) => await servers.GetAsync(ct);

    /// <summary>The tables of the job storage and of the task history, the jobs of each state and the clean-up jobs.</summary>
    [HttpGet("storage", Name = nameof(JobsConsoleController) + "." + nameof(Storage))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public ActionResult<JobStorageDto> Storage() => storage.Get();
}
