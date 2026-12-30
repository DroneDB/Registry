using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Attributes;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.ShareLinks;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// The share links of a dataset (managed by those who may edit it) and the one public endpoint that opens a link for a
/// visitor. The management does not touch the files of the dataset, so it answers also while the dataset is busy.
/// </summary>
[ApiController]
[Produces("application/json")]
public class ShareLinksController : ControllerBaseEx
{
    private const string Links = RoutesHelper.DatasetPrefix + "/links";
    private const string Link = Links + "/{id}";

    // A token and a password of 128 characters, with room for any encoding of them
    private const long MaxOpenBytes = 16 * 1024;

    private readonly ShareLinkManager _links;
    private readonly ShareLinkOpener _opener;

    public ShareLinksController(ShareLinkManager links, ShareLinkOpener opener)
    {
        _links = links;
        _opener = opener;
    }

    /// <summary>The share links of the dataset, newest first.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset.</response>
    [HttpGet(Links, Name = nameof(ShareLinksController) + "." + nameof(List))]
    [Authorize]
    [SkipDatasetBusyCheck]
    [ProducesResponseType(typeof(IEnumerable<ShareLinkDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IEnumerable<ShareLinkDto>>> List(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug, CancellationToken ct) =>
        Ok(await _links.List(orgSlug, dsSlug, ct));

    /// <summary>Creates a share link of a private dataset.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="request">The link.</param>
    /// <response code="400">A field is refused; <c>errors</c> names it.</response>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset.</response>
    /// <response code="409">The dataset is not private, its organization has no active owner, or it has 50 links.</response>
    [HttpPost(Links, Name = nameof(ShareLinksController) + "." + nameof(Create))]
    [Authorize]
    [SkipDatasetBusyCheck]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ShareLinkDto>> Create(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromBody] ShareLinkCreateDto? request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await _links.Create(orgSlug, dsSlug, request, ct));

    /// <summary>Changes a share link.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="id">The link.</param>
    /// <param name="request">The new values, with the version the link was read at.</param>
    /// <response code="400">A field is missing or refused; <c>errors</c> names it.</response>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset, or it has no such link.</response>
    /// <response code="409">The version of the request is not the stored one: someone else wrote since.</response>
    [HttpPut(Link, Name = nameof(ShareLinksController) + "." + nameof(Update))]
    [Authorize]
    [SkipDatasetBusyCheck]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ShareLinkDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ShareLinkDto>> Update(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromRoute, Required] Guid id,
        [FromBody] ShareLinkUpdateDto? request, CancellationToken ct) =>
        await _links.Update(orgSlug, dsSlug, id, request, ct);

    /// <summary>Deletes a share link; a link that is already deleted is no error.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="dsSlug">The dataset slug.</param>
    /// <param name="id">The link.</param>
    /// <response code="403">The current user may not edit the dataset.</response>
    /// <response code="404">There is no such dataset.</response>
    [HttpDelete(Link, Name = nameof(ShareLinksController) + "." + nameof(Delete))]
    [Authorize]
    [SkipDatasetBusyCheck]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string dsSlug,
        [FromRoute, Required] Guid id, CancellationToken ct)
    {
        await _links.Delete(orgSlug, dsSlug, id, ct);
        return NoContent();
    }

    /// <summary>Opens a share link for a visitor and sets the cookie of the link session.</summary>
    /// <remarks>
    /// The answer is <c>{"state":"password-required"}</c> when the link has a password and the request has none, and
    /// <c>{"state":"open","orgSlug":...,"dsSlug":...}</c> with the cookie when the link opened.
    /// </remarks>
    /// <param name="request">The token of the address and, when asked for, the password.</param>
    /// <response code="400">The request has no token (<c>errors.token</c>), or the password is not correct (<c>errors.password</c>).</response>
    /// <response code="404">The link does not work.</response>
    /// <response code="410">The link has ended.</response>
    /// <response code="429">Too many incorrect passwords; <c>Retry-After</c> says when to try again.</response>
    [HttpPost(RoutesHelper.ShareRadix + "/links/open", Name = nameof(ShareLinksController) + "." + nameof(Open))]
    [AllowAnonymous]
    [RequestSizeLimit(MaxOpenBytes)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ShareLinkOpenResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ShareLinkOpenResultDto>> Open(
        [FromBody] ShareLinkOpenDto? request, CancellationToken ct) =>
        await _opener.OpenAsync(HttpContext, request, ct);
}
