using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Controllers;

/// <summary>
/// The jobs console (admin): the system jobs, the recurring jobs, the failures, the detail of one job and the actions on
/// jobs.
/// </summary>
[Authorize]
[ApiController]
[Route(RoutesHelper.SystemRadix + "/jobs")]
[Produces("application/json")]
public class JobsConsoleJobsController(SystemJobsService systemJobs, JobDetailService details,
    RecurringJobsReader recurring, RecurringJobTrigger trigger, JobActionsService actions,
    FailureGroupsService failures) : ControllerBaseEx
{
    /// <summary>The system jobs of one state, the newest first.</summary>
    /// <param name="state"><c>Failed</c> (default), <c>Processing</c>, <c>Enqueued</c>, <c>Scheduled</c>, <c>Succeeded</c> or <c>Deleted</c>.</param>
    /// <param name="type"><c>recurring</c>, <c>email</c>, <c>cleanup</c> or <c>other</c>.</param>
    /// <param name="queue">Only the jobs of this queue.</param>
    /// <param name="from">Where the read continues: the <c>next</c> of the previous answer.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("system", Name = nameof(JobsConsoleJobsController) + "." + nameof(SystemJobs))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SystemJobPageDto>> SystemJobs([FromQuery] string? state, [FromQuery] string? type,
        [FromQuery] string? queue, [FromQuery] int from = 0, CancellationToken ct = default) =>
        await systemJobs.ListAsync(state, type, queue, from, ct);

    /// <summary>The recurring jobs with the outcome of their last run.</summary>
    [HttpGet("recurring", Name = nameof(JobsConsoleJobsController) + "." + nameof(Recurring))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public ActionResult<IEnumerable<RecurringJobDto>> Recurring() =>
        Answer<IEnumerable<RecurringJobDto>>(recurring.Read());

    /// <summary>Runs a recurring job now, besides its schedule.</summary>
    /// <param name="id">The id of the recurring job.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("recurring/{id}/trigger", Name = nameof(JobsConsoleJobsController) + "." + nameof(Trigger))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<JobAcceptedDto>> Trigger([FromRoute, Required] string id, CancellationToken ct) =>
        await trigger.TriggerAsync(id, ct);

    /// <summary>Cancels, retries, deletes or requeues 1 to 20 jobs, each on its own.</summary>
    /// <remarks>
    /// A task can be cancelled, retried and deleted, as on the page of its dataset; a job that is no task can be
    /// requeued and deleted. The answer says of each job whether it was done, or why it was refused.
    /// </remarks>
    /// <param name="request">The action and the job ids.</param>
    /// <param name="ct">Cancellation: the jobs after the one in progress are left alone.</param>
    [HttpPost("actions", Name = nameof(JobsConsoleJobsController) + "." + nameof(Act))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobActionResultsDto>> Act([FromBody] JobActionRequestDto request,
        CancellationToken ct) => await actions.RunAsync(request, ct);

    /// <summary>The tasks that failed in a window and are still failed, grouped by what went wrong.</summary>
    /// <param name="range"><c>24h</c> (default), <c>7d</c> or <c>30d</c>.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("failures", Name = nameof(JobsConsoleJobsController) + "." + nameof(Failures))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<FailureReportDto>> Failures([FromQuery] string? range, CancellationToken ct) =>
        await failures.GetAsync(range, ct);

    /// <summary>Everything about one job: timeline, error, parameters, related tasks, console.</summary>
    /// <param name="id">The job id.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id}", Name = nameof(JobsConsoleJobsController) + "." + nameof(Detail))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JobDetailDto>> Detail([FromRoute, Required] string id, CancellationToken ct) =>
        await details.GetAsync(id, ct);
}
