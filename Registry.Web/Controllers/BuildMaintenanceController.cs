using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Maintenance;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Controllers;

/// <summary>
/// Build and index maintenance across datasets: the build cleanup,
/// the system rescan, the pending-build sweep status, the job index retention, the artifact completeness check,
/// the image metadata check, the video rescan.
/// Admin only.
/// </summary>
/// <remarks>Moved out of <see cref="SystemController"/>.</remarks>
[Authorize]
[ApiController]
[Route(RoutesHelper.SystemRadix)]
[Produces("application/json")]
public class BuildMaintenanceController : ControllerBaseEx
{
    private readonly BuildMaintenance _maintenance;

    public BuildMaintenanceController(BuildMaintenance maintenance) => _maintenance = maintenance;

    /// <summary>
    /// Cleans up build artifacts and stale entries. It works on a single dataset, all datasets in
    /// an organization, or every dataset in the system. Admin only.
    /// When more than one dataset is targeted, the cleanup is enqueued as background jobs.
    /// </summary>
    /// <param name="request">
    /// Selects the cleanup scope. When both slugs are null the cleanup runs across all
    /// organizations. When only OrganizationSlug is set the cleanup runs across all
    /// datasets in that organization. When both are set the cleanup targets a single
    /// dataset and runs synchronously.
    /// </param>
    /// <returns>The cleanup result with removed entries/builds (sync) or job id (async).</returns>
    [HttpPost("cleanup", Name = SystemRoutes.Prefix + nameof(Cleanup))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CleanupBuildResultDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<CleanupBuildResultDto>> Cleanup([FromBody] CleanupBuildRequestDto? request, CancellationToken ct)
    {
        var result = await _maintenance.CleanupBuildAsync(request, ct: ct);
        return result.Async ? Accepted(result) : result;
    }

    /// <summary>
    /// Rescans the index entries that match a type and/or extension filter. It works across all
    /// organizations, one organization or one dataset, e.g. to re-read every DWG drawing
    /// after DroneDB learns the format. Admin only.
    /// A background job submits one rescan-index task per dataset that holds matching
    /// entries; each task re-reads those entries and rebuilds only them.
    /// </summary>
    /// <param name="request">
    /// Scope (OrganizationSlug, DatasetSlug; both null for every dataset) and filters
    /// (Types, Extensions; an entry must match both, at least one is required).
    /// </param>
    /// <returns>The id of the background job that submits the dataset tasks.</returns>
    [HttpPost("rescan", Name = SystemRoutes.Prefix + nameof(Rescan))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(typeof(RescanJobDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<RescanJobDto>> Rescan([FromBody] RescanRequestDto request, CancellationToken ct)
    {
        return Accepted(await _maintenance.RescanAsync(request ?? new RescanRequestDto(), ct: ct));
    }

    /// <summary>
    /// Gets the status of the build pending background job.
    /// </summary>
    /// <returns>The current status of the build pending job including metrics and next scheduled run.</returns>
    [HttpGet("build-pending-status", Name = SystemRoutes.Prefix + nameof(GetBuildPendingStatus))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public ActionResult<BuildPendingStatusDto> GetBuildPendingStatus([FromServices] BuildPendingService pending)
    {
        return pending.GetStatus();
    }

    /// <summary>
    /// Removes old terminal (Succeeded/Failed/Deleted) records from the JobIndices table.
    /// Useful for manual cleanup when the table has grown too large.
    /// </summary>
    /// <param name="retentionDays">Optional override for retention period in days. Uses the configured default when omitted.</param>
    /// <returns>Cleanup result with the number of records deleted.</returns>
    [HttpPost("cleanup-jobindices", Name = SystemRoutes.Prefix + nameof(CleanupJobIndices))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<CleanupJobIndicesResultDto>> CleanupJobIndices([FromQuery] int? retentionDays = null, CancellationToken ct = default)
    {
        return await _maintenance.CleanupJobIndicesAsync(retentionDays, ct: ct);
    }

    /// <summary>
    /// Triggers an immediate, one-off run of the artifact completeness checker.
    /// Scans every entry in every dataset and enqueues a rebuild for any
    /// buildable entry whose build output is missing or empty.
    /// </summary>
    /// <returns>The Hangfire job id of the enqueued scan.</returns>
    [HttpPost("check-artifact-completeness",
        Name = SystemRoutes.Prefix + nameof(CheckArtifactCompleteness))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public ActionResult<JobAcceptedDto> CheckArtifactCompleteness([FromServices] IBackgroundJobsProcessor jobs)
    {
        var jobId = jobs.Enqueue<ArtifactCompletenessCheckerService>(
            s => s.CheckAndQueueAsync(null, CancellationToken.None));

        return Accepted(new JobAcceptedDto(jobId));
    }

    /// <summary>
    /// Rescans the photos of a scope whose image metadata is damaged or unreadable. Admin only.
    /// A background job checks the metadata of the photos of every dataset of the scope (all organizations, one
    /// organization or one dataset) and rescans the photos whose metadata is damaged or unreadable, so that the index
    /// gets what DroneDB can recover from them. It runs one dataset at a time, in batches of 100 photos, does not lock
    /// the datasets (a dataset that becomes busy is left incomplete) and queues no build. Only one run works at a time:
    /// a run started while another one works ends at once, and the call has to be repeated.
    /// </summary>
    /// <param name="request">
    /// Optional scope (OrganizationSlug, DatasetSlug; both null, or no body, for every dataset).
    /// </param>
    /// <returns>The id of the background job.</returns>
    [HttpPost("check-image-metadata", Name = SystemRoutes.Prefix + nameof(CheckImageMetadata))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(typeof(JobAcceptedDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobAcceptedDto>> CheckImageMetadata([FromBody] CheckImageMetadataRequestDto? request,
        CancellationToken ct)
    {
        return Accepted(await _maintenance.CheckImageMetadataAsync(request, ct));
    }

    /// <summary>
    /// Rescans the videos of a scope that were not read, and queues their flight tracks.
    /// Admin only. Run it once after the upgrade to the DroneDB release that reads videos.
    /// A background job rescans the MP4, MOV and M4V videos of every dataset of the scope (all organizations, one
    /// organization or one dataset) that have no cover information yet, or a warning that they or their telemetry were
    /// not read, then queues the builds of those with a position. It runs one dataset at a time, a few videos at a time,
    /// and does not lock the datasets (a dataset that becomes busy is left incomplete). Every video is read in full.
    /// Only one run works at a time: a run started while another one works ends at once, and the call has to be
    /// repeated.
    /// </summary>
    /// <param name="request">
    /// Optional scope (OrganizationSlug, DatasetSlug; both null, or no body, for every dataset).
    /// </param>
    /// <returns>The id of the background job.</returns>
    [HttpPost("rescan-videos", Name = SystemRoutes.Prefix + nameof(RescanVideos))]
    [Authorize(Policy = Policies.Admin)]
    [ProducesResponseType(typeof(JobAcceptedDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JobAcceptedDto>> RescanVideos([FromBody] RescanVideosRequestDto? request,
        CancellationToken ct)
    {
        return Accepted(await _maintenance.RescanVideosAsync(request, ct));
    }
}
