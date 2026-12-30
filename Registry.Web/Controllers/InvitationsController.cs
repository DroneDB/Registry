using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Filters;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Teams;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// What the page of an invitation link asks. The token is in the body, so it is in no address that a server logs.
/// </summary>
[AllowAnonymous]
[RequiresInvitations]
[ApiController]
[Route(RoutesHelper.InvitationsRadix)]
[Produces("application/json")]
public class InvitationsController : ControllerBaseEx
{
    private readonly InvitationLookup _invitations;
    private readonly InvitationAcceptance _acceptance;

    public InvitationsController(InvitationLookup invitations, InvitationAcceptance acceptance)
    {
        _invitations = invitations;
        _acceptance = acceptance;
    }

    /// <summary>
    /// What an invitation link offers.
    /// </summary>
    [HttpPost("open", Name = nameof(OpenInvitation))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<InvitationOpeningDto>> OpenInvitation([FromBody] InvitationTokenRequestDto model,
        CancellationToken ct) => await _invitations.OpenAsync(model.Token!, HttpContext, ct);

    /// <summary>
    /// Accepts an invitation and answers as a sign-in does.
    /// </summary>
    /// <remarks>
    /// With a new account, an existing one or the session. It is not cancelled with the request: it runs to its end or
    /// leaves nothing.
    /// </remarks>
    [HttpPost("accept", Name = nameof(AcceptInvitation))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status410Gone)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AcceptInvitationResponse>> AcceptInvitation(
        [FromBody] AcceptInvitationRequestDto model, CancellationToken ct) =>
        await _acceptance.AcceptAsync(model, HttpContext, ct);
}
