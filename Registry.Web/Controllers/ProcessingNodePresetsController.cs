using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Processing;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// The templates an organization administrator adds a processing node from (<c>webodm-lightning</c>): not nodes, never rows
/// of a node picker. Empty while the operator disabled the built-in presets.
/// </summary>
[Authorize]
[ApiController]
[Route(RoutesHelper.SystemRadix + "/processingNodes/presets")]
[Produces("application/json")]
public class ProcessingNodePresetsController : ControllerBaseEx
{
    private readonly UserNodeAccess _access;
    private readonly NodePresetCatalog _presets;

    public ProcessingNodePresetsController(UserNodeAccess access, NodePresetCatalog presets)
    {
        _access = access;
        _presets = presets;
    }

    /// <summary>The presets a node may be made from: none when the built-in ones are disabled.</summary>
    /// <response code="403">The nodes users add are off for the caller.</response>
    [HttpGet(Name = nameof(ProcessingNodePresetsController) + "." + nameof(List))]
    [ProducesResponseType(typeof(IReadOnlyList<NodePresetDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<NodePresetDto>>> List(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _access.EnsureEnabledAsync(null);
        return Answer(_presets.Describe());
    }
}
