using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.Photogrammetry;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// What a photogrammetry run would take from a dataset. The run itself is the <c>photogrammetry</c> task.
/// </summary>
[ApiController]
[Route(RoutesHelper.DatasetPrefix + "/tasks/photogrammetry")]
[Produces("application/json")]
public class PhotogrammetryController : ControllerBaseEx
{
    private readonly PhotogrammetryPreviewService _preview;

    public PhotogrammetryController(PhotogrammetryPreviewService preview)
    {
        _preview = preview;
    }

    /// <summary>
    /// Previews the source of a photogrammetry run.
    /// </summary>
    /// <remarks>
    /// Gives the items of one level of the selection, how much would be sent and what could make the run fail. Writes
    /// nothing and calls no processing node. Without <c>exclude</c> the answer proposes what to leave out: the results of
    /// earlier runs and the files the engine would misread.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="request">The selected files and folders, what is left out of them, the folder to list and the node.</param>
    /// <response code="400">The selection is malformed, a path is not in the dataset, or the node is refused.</response>
    /// <response code="403">The current user may not run photogrammetry on the dataset.</response>
    /// <response code="404">There is no such dataset or node.</response>
    /// <response code="409">The dataset is busy.</response>
    [HttpPost("preview", Name = nameof(PhotogrammetryController) + "." + nameof(Preview))]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PhotogrammetryPreviewDto>> Preview(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromBody] PhotogrammetryPreviewRequestDto? request, CancellationToken ct)
        => await _preview.PreviewAsync(orgSlug, dsSlug, request, ct);
}
