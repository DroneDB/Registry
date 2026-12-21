using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Attributes;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Objects;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// The coordinate system of the GeoTIFF files of a dataset: where files would be with a coordinate system, and which
/// coordinate system the files that have none probably had. The change itself is the <c>set-raster-crs</c> task.
/// </summary>
[ApiController]
[Route(RoutesHelper.DatasetPrefix)]
[Produces("application/json")]
public class RasterCrsController : ControllerBaseEx
{
    // 100 paths of a dataset, a coordinate system of 16384 characters (4 bytes each at most) and the rest of the body
    private const long MaxRequestBytes = 1024 * 1024;

    private readonly RasterCrsService _crs;

    public RasterCrsController(RasterCrsService crs)
    {
        _crs = crs;
    }

    /// <summary>
    /// Previews a coordinate system for GeoTIFF files.
    /// </summary>
    /// <remarks>
    /// Gives the coordinate system each file has now and, with a <c>crs</c>, where the file would be on the earth with it.
    /// Writes nothing and reads no pixel. A file that cannot be placed is no error: its <c>placeable</c> is false and its
    /// <c>reason</c> says why. Without <c>crs</c> the answer tells only the coordinate system of each file.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="request">The files (1 to 100 paths of <c>.tif</c>, <c>.tiff</c> or <c>.cog</c> rasters or images) and
    /// the coordinate system: an EPSG code, WKT or a PROJ string of at most 16384 characters, or none.</param>
    /// <returns>libddb's JSON: <c>requested</c> (the coordinate system asked for, or null) and <c>files</c>, one object per
    /// path in the order of the request, with <c>current</c>, <c>placeable</c>, <c>reason</c>, <c>footprint</c>,
    /// <c>center</c> and <c>warnings</c>.</returns>
    /// <response code="400">A file is not an eligible GeoTIFF, the number of files is not 1 to 100, or the coordinate system is too long or is not one a raster can have.</response>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset, or a file is not in it.</response>
    /// <response code="413">The body is larger than 1 MB.</response>
    [HttpPost("raster-crs/preview", Name = nameof(RasterCrsController) + "." + nameof(Preview))]
    [RequestSizeLimit(MaxRequestBytes)]
    [EnforceContentLength(MaxRequestBytes, "Coordinate system preview request")]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Preview(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromBody] RasterCrsPreviewRequestDto? request, CancellationToken ct)
    {
        var json = await _crs.PreviewAsync(orgSlug, dsSlug, request, ct);
        return Content(json, "application/json");
    }

    /// <summary>
    /// Suggests the coordinate system of GeoTIFF files that have none, each with the evidence for it.
    /// </summary>
    /// <remarks>
    /// The evidence is a name of a coordinate system that stays in the bytes of the file, a <c>.prj</c> or
    /// <c>.aux.xml</c> file next to it, and the other rasters of this dataset that lie nearby. A file that has a
    /// coordinate system already gets no suggestion. Nothing is set: the user decides, and sets it with the task.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="request">The files: 1 to 100 paths of <c>.tif</c>, <c>.tiff</c> or <c>.cog</c> rasters or images.</param>
    /// <returns>libddb's JSON: <c>files</c>, one object per path in the order of the request, with its
    /// <c>suggestions</c>, each with a <c>crs</c> the preview and the task accept, its <c>name</c>, its <c>epsg</c> and its
    /// <c>evidence</c>.</returns>
    /// <response code="400">A file is not an eligible GeoTIFF, or the number of files is not 1 to 100.</response>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset, or a file is not in it.</response>
    /// <response code="413">The body is larger than 1 MB.</response>
    [HttpPost("raster-crs/suggestions", Name = nameof(RasterCrsController) + "." + nameof(Suggest))]
    [RequestSizeLimit(MaxRequestBytes)]
    [EnforceContentLength(MaxRequestBytes, "Coordinate system suggestions request")]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Suggest(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromBody] RasterCrsSuggestionsRequestDto? request, CancellationToken ct)
    {
        var json = await _crs.SuggestAsync(orgSlug, dsSlug, request, ct);
        return Content(json, "application/json");
    }
}
