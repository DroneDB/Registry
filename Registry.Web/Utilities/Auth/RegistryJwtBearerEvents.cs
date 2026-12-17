using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// What the Registry adds to the JWT bearer authentication, so that every endpoint reads the same outcome of it:
/// <list type="bullet">
/// <item>A request that sends the <c>Authorization</c> header more than once is refused by the authentication itself
/// (<see cref="AuthorizationHeader"/>: which value would be the client's?). The handler would otherwise read the values
/// joined, and an empty one next to a valid token is the token: the request would be signed in on the endpoints that
/// require a user and refused as signed in (403) on the others. Refused here, it is anonymous with a failed
/// authentication everywhere: the documented 401 and its challenge, like a token the server does not accept.</item>
/// <item>A JWT issued before the password of its user changed ends its session. The token carries the security stamp
/// the user had when it was issued (<see cref="Policies.SecurityStampClaimType"/>); Identity replaces the stamp whenever
/// the password changes, so a token whose stamp is not the user's current one is refused (401) on every request, and on
/// a refresh, which is a request like any other; on an endpoint that serves anonymous callers as well, when the client
/// sends it in its <c>Authorization</c> header (<see cref="PresentedTokenRequirement"/>, which says why the auth cookie
/// and the <c>[AllowAnonymous]</c> endpoints are not). The token that the password change itself returns carries the
/// new stamp, so the user who changed the password stays signed in. A token without the claim, issued before it
/// existed, is accepted until it expires. The current stamp comes from the cached snapshot
/// (<see cref="IUserAuthSnapshotProvider"/>), which a password change invalidates.</item>
/// </list>
/// </summary>
public sealed class RegistryJwtBearerEvents : JwtBearerEvents
{
    /// <summary>Why a token with an old stamp is refused (it is for the log; the client gets a 401).</summary>
    public const string StaleStampMessage = "The security stamp of the user changed since the token was issued";

    /// <summary>Why a request that sends the header more than once is refused (for the log; the client gets a 401).</summary>
    public const string AmbiguousHeaderMessage = "The Authorization header is sent more than once";

    private readonly IUserAuthSnapshotProvider _snapshots;

    public RegistryJwtBearerEvents(IUserAuthSnapshotProvider snapshots)
    {
        _snapshots = snapshots;
    }

    public override Task MessageReceived(MessageReceivedContext context)
    {
        if (AuthorizationHeader.Of(context.Request).IsAmbiguous)
            context.Fail(AmbiguousHeaderMessage);
        return Task.CompletedTask;
    }

    public override async Task TokenValidated(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var stamp = principal?.FindFirstValue(Policies.SecurityStampClaimType);
        var userId = principal?.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrEmpty(stamp) || string.IsNullOrEmpty(userId))
            return;

        var snapshot = await _snapshots.GetAsync(userId);
        if (!snapshot.Exists || snapshot.SecurityStamp != stamp)
            context.Fail(StaleStampMessage);
    }
}
