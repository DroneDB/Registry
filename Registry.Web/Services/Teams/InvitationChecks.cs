using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Users;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Teams;

/// <summary>What an acceptance found about who accepts, when nothing speaks against it.</summary>
/// <param name="Deactivated">The user is deactivated and is to be enabled.</param>
/// <param name="Plan">The plan the provider sent with the password, or null: the stored one stays.</param>
public sealed record InvitationVerdict(bool Deactivated, AccountPlan? Plan);

/// <summary>
/// The refusals of an acceptance that do not come from the credentials: the places of the plan, and whether this account
/// may join, with the questions that the person has to say yes to first.
/// </summary>
public sealed class InvitationChecks
{
    private readonly UserManager<User> _userManager;
    private readonly UserPlans _plans;
    private readonly OwnedOpenData _openData;
    private readonly TeamSeats _seats;
    private readonly IdentityProviderOptions _identity;
    private readonly ILogger<InvitationChecks> _logger;

    public InvitationChecks(UserManager<User> userManager, UserPlans plans, OwnedOpenData openData, TeamSeats seats,
        IOptions<IdentityProviderOptions> identity, ILogger<InvitationChecks> logger)
    {
        _userManager = userManager;
        _plans = plans;
        _openData = openData;
        _seats = seats;
        _identity = identity.Value;
        _logger = logger;
    }

    /// <summary>Refuses the acceptance when a plan has become too small for who accepts.</summary>
    /// <param name="pending">The invitations.</param>
    /// <param name="userId">Id of who accepts, or null when it is not known.</param>
    public Task EnsureRoomAsync(PendingInvitations pending, string? userId) =>
        pending.EnsureRoomAsync(_seats, userId);

    /// <summary>
    /// Refuses <paramref name="person"/> where the account may not join, or has not confirmed what joining does.
    /// </summary>
    public async Task<InvitationVerdict> EnsureMayJoinAsync(PendingInvitations pending, InvitedPerson person,
        AcceptInvitationRequestDto request, CancellationToken ct = default)
    {
        var deactivated = await IsToBeEnabledAsync(person);

        // A session keeps the stored plan, which a server that takes plans must have
        if (person.Answer == null && person.User != null && _identity.ExternalAuthSendsPlans &&
            AccountPlan.Stored(person.User.Metadata).State == PlanState.Unknown)
            throw InvitationRefusals.SignInNeeded(person.UserName);

        if (person.NewPassword == null && !request.ConfirmAddress &&
            !string.Equals(person.Address, pending.Email, StringComparison.OrdinalIgnoreCase))
            throw InvitationRefusals.OtherAddress(person.UserName, person.Address);

        if (person.User != null && pending.Invitations.Any(i => i.Organization.OwnerId == person.User.Id))
            throw InvitationRefusals.OwnOrganization();

        var plan = person.Answer == null ? null : _plans.Received(person.UserName, person.Answer.Metadata);
        if (!request.ConfirmClose && !deactivated)
            await EnsureNothingClosesAsync(person, plan, ct);

        return new InvitationVerdict(deactivated, plan);
    }

    /// <summary>
    /// Refuses a deactivated user, unless the server takes plans and the website has just accepted the password: the
    /// deactivation may then be what the end of a plan did before plans were sent.
    /// </summary>
    /// <returns>Whether the user is deactivated, and so to be enabled.</returns>
    private async Task<bool> IsToBeEnabledAsync(InvitedPerson person)
    {
        if (person.User == null ||
            !await _userManager.IsInRoleAsync(person.User, ApplicationDbContext.DeactivatedRoleName))
            return false;

        if (person.Answer == null || !_identity.ExternalAuthSendsPlans)
        {
            _logger.LogWarning("Invitation refused: user {UserName} is deactivated", person.UserName);
            throw new UnauthorizedException("Unauthorized", noRetry: false);
        }

        return true;
    }

    // An account that loses its plan with this sign-in closes what it shows to others: the person must say yes
    private async Task EnsureNothingClosesAsync(InvitedPerson person, AccountPlan? plan, CancellationToken ct)
    {
        if (plan?.State != PlanState.None || person.User == null ||
            AccountPlan.Stored(person.User.Metadata).State == PlanState.None ||
            await _plans.IsAdministratorAsync(person.User, person.Answer!.Metadata))
            return;

        var organizations = await _openData.OrganizationsAsync(person.User.Id, ct);
        if (organizations.Count > 0)
            throw InvitationRefusals.ClosesData(organizations);
    }
}
