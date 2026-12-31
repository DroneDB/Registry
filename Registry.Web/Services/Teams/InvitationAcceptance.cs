using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Users;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The acceptance of the invitations of one link (<c>POST /invitations/accept</c>). The checks come in a fixed order and
/// the first that applies gives the answer: the link, the limit of attempts, the places of the plan, the credentials and
/// then whether the account may join. Only after them is anything written on this server.
/// </summary>
public sealed class InvitationAcceptance
{
    private readonly InvitationLookup _invitations;
    private readonly InvitationSignIn _signIn;
    private readonly InvitationChecks _checks;
    private readonly InvitationJoin _join;
    private readonly UserPlans _plans;
    private readonly JwtTokenIssuer _tokens;
    private readonly SignInThrottle _throttle;

    public InvitationAcceptance(InvitationLookup invitations, InvitationSignIn signIn, InvitationChecks checks,
        InvitationJoin join, UserPlans plans, JwtTokenIssuer tokens, SignInThrottle throttle)
    {
        _invitations = invitations;
        _signIn = signIn;
        _checks = checks;
        _join = join;
        _plans = plans;
        _tokens = tokens;
        _throttle = throttle;
    }

    /// <summary>Accepts the invitations of the link and starts the session of who accepts.</summary>
    /// <param name="request">The request.</param>
    /// <param name="http">Its context.</param>
    /// <param name="ct">Ends the reads before the credentials are used; from there the acceptance runs to its end.</param>
    public async Task<AcceptInvitationResponse> AcceptAsync(AcceptInvitationRequestDto request, HttpContext http,
        CancellationToken ct = default)
    {
        var pending = await _invitations.RequireAsync(request.Token!, http, ct);
        _throttle.EnsureAllowed(http);

        var session = await _signIn.SessionUserAsync(http);
        var withSession = request.NewPassword == null && string.IsNullOrEmpty(request.Password);

        // Before a password is used or an account made: a full team makes nothing
        await _checks.EnsureRoomAsync(pending, withSession ? session?.Id : null);

        var person = await _signIn.IdentifyAsync(request, pending.Email, session, http);
        var verdict = await _checks.EnsureMayJoinAsync(pending, person, request, CancellationToken.None);
        var (user, organizations) = await _join.JoinAsync(pending, person, verdict);

        // As at a sign-in: who has a plan has an own organization
        if (verdict.Plan != null && AccountPlan.Stored(user.Metadata).State == PlanState.Active)
            await _plans.EnsureOwnOrganizationAsync(user, CancellationToken.None);

        return new AcceptInvitationResponse(await _tokens.SessionAsync(user), organizations);
    }
}
