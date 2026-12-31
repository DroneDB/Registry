using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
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
/// The people of an owner account, the invitations to them and the log of what was done to them. All of it exists only
/// where invitations are on.
/// </summary>
[Authorize]
[RequiresInvitations]
[ApiController]
[Produces("application/json")]
public class TeamController : ControllerBaseEx
{
    private const string People = RoutesHelper.TeamRadix + "/people";
    private const int DefaultActivityLimit = 50;
    private const int MaxActivityLimit = 100;

    private const string Invitations = RoutesHelper.TeamRadix + "/invitations";

    private readonly TeamPeople _people;
    private readonly TeamInvitations _invitations;

    public TeamController(TeamPeople people, TeamInvitations invitations)
    {
        _people = people;
        _invitations = invitations;
    }

    /// <summary>
    /// Invites addresses to organizations of one owner.
    /// </summary>
    /// <remarks>
    /// For who may manage the members of each of them: one e-mail with one link for each address.
    /// </remarks>
    [HttpPost(Invitations, Name = nameof(SendInvitations))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<InvitationResultsDto>> SendInvitations([FromBody] SendInvitationsRequestDto model,
        CancellationToken ct) => await _invitations.SendAsync(model, ct);

    /// <summary>
    /// The invitations to an organization, for who may manage its members.
    /// </summary>
    /// <param name="orgSlug">The organization slug.</param>
    [HttpGet(RoutesHelper.OrganizationsRadix + "/{orgSlug}/invitations", Name = nameof(GetOrganizationInvitations))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OrganizationInvitationsDto>> GetOrganizationInvitations(
        [FromRoute, Required] string orgSlug, CancellationToken ct) => await _invitations.ListAsync(orgSlug, ct);

    /// <summary>
    /// Changes the level of an invitation.
    /// </summary>
    /// <param name="id">Id of the invitation.</param>
    /// <param name="model">The new level.</param>
    [HttpPut(Invitations + "/{id}", Name = nameof(ChangeInvitation))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<InvitationDto>> ChangeInvitation([FromRoute] Guid id,
        [FromBody] InvitationLevelRequestDto model, CancellationToken ct) =>
        await _invitations.ChangeLevelAsync(id, model.Permissions!.Value, ct);

    /// <summary>
    /// Sends an invitation again, with a new link.
    /// </summary>
    /// <param name="id">Id of the invitation.</param>
    [HttpPost(Invitations + "/{id}/send", Name = nameof(SendInvitationAgain))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<InvitationDto>> SendInvitationAgain([FromRoute] Guid id, CancellationToken ct) =>
        await _invitations.SendAgainAsync(id, ct);

    /// <summary>
    /// Cancels an invitation; also when it is gone already.
    /// </summary>
    /// <param name="id">Id of the invitation.</param>
    [HttpDelete(Invitations + "/{id}", Name = nameof(CancelInvitation))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CancelInvitation([FromRoute] Guid id, CancellationToken ct)
    {
        await _invitations.CancelAsync(id, ct);
        return NoContent();
    }

    /// <summary>
    /// The people of the signed-in owner: members, invitations and the places of the plan.
    /// </summary>
    [HttpGet(People, Name = nameof(GetTeam))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<TeamDto>> GetTeam(CancellationToken ct) => await _people.GetAsync(ct);

    /// <summary>
    /// Removes a user from every organization of the signed-in owner.
    /// </summary>
    /// <param name="userName">The user name.</param>
    [HttpDelete(People + "/{userName}", Name = nameof(RemoveFromTeam))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveFromTeam([FromRoute, Required] string userName, CancellationToken ct)
    {
        await _people.RemoveAsync(userName, ct);
        return NoContent();
    }

    /// <summary>
    /// The log of the account of the signed-in owner, newest first.
    /// </summary>
    /// <param name="before">Only the records before this id.</param>
    /// <param name="limit">The most records to return.</param>
    [HttpGet(RoutesHelper.TeamRadix + "/activity", Name = nameof(GetTeamActivity))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<List<ActivityDto>>> GetTeamActivity([FromQuery] long? before,
        [FromQuery, Range(1, MaxActivityLimit)] int limit = DefaultActivityLimit, CancellationToken ct = default) =>
        await _people.ActivityAsync(before, limit, ct);

    /// <summary>
    /// The log of one organization, newest first, for who may manage its members.
    /// </summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="before">Only the records before this id.</param>
    /// <param name="limit">The most records to return.</param>
    [HttpGet(RoutesHelper.OrganizationsRadix + "/{orgSlug}/activity", Name = nameof(GetOrganizationActivity))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<List<ActivityDto>>> GetOrganizationActivity([FromRoute, Required] string orgSlug,
        [FromQuery] long? before, [FromQuery, Range(1, MaxActivityLimit)] int limit = DefaultActivityLimit,
        CancellationToken ct = default) =>
        await _people.ActivityAsync(orgSlug, before, limit, ct);
}
