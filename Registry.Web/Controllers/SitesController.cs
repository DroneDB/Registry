using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Controllers;

/// <summary>The custom subdomains, for the administrators of the server.</summary>
[Authorize(Policy = Policies.Admin)]
[ApiController]
[Route(RoutesHelper.SystemRadix + "/sites")]
[Produces("application/json")]
public class SitesController : ControllerBaseEx
{
    private readonly SiteAdministration _sites;

    public SitesController(SiteAdministration sites)
    {
        _sites = sites;
    }

    /// <summary>
    /// Every custom subdomain.
    /// </summary>
    [HttpGet(Name = SystemRoutes.Prefix + nameof(GetSites))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<SiteDto>>> GetSites(CancellationToken ct) =>
        Answer(await _sites.ListAsync(ct));

    /// <summary>
    /// Stops or starts a site.
    /// </summary>
    /// <param name="id">The id of the site.</param>
    /// <param name="request">Whether it is stopped.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id}", Name = SystemRoutes.Prefix + nameof(SetSiteState))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetSiteState([FromRoute] Guid id, [FromBody, Required] SiteStateRequestDto request,
        CancellationToken ct)
    {
        await _sites.SetStoppedAsync(id, request.Stopped, ct);
        return NoContent();
    }
}
