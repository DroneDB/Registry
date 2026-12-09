using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Registry.Web.Middlewares;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// The requirement of the fallback policy (<see cref="Policies.AddRegistryPolicies"/>), the policy of every endpoint
/// that declares no authorization of its own: those that serve anonymous callers and signed-in users alike, the access
/// to a public dataset decided per caller. A token the client sends there is a claim to be a user, and one that the
/// authentication refuses (its security stamp changed with the password, it expired, its signature is not ours) is
/// answered 401, as on an endpoint that requires a user: served as anonymous instead, a client that signed in would go
/// on as if signed in, and learn that its session has ended only on a private resource. Checked by
/// <see cref="PresentedTokenAuthorizationHandler"/>.
/// <para>
/// Only the client's own <c>Authorization</c> header counts. The auth cookie (<see cref="JwtInCookieMiddleware"/>) is
/// sent by the browser with every request of the page, and an HttpOnly one cannot be cleared by a page that has no
/// session any more: its refused token makes the request anonymous, as before, so anonymous browsing goes on. An
/// endpoint with <c>[AllowAnonymous]</c> (the sign-in, the sign-out) is never refused: the authorization does not run
/// there.
/// </para>
/// </summary>
public sealed class PresentedTokenRequirement : IAuthorizationRequirement;

/// <summary>Passes <see cref="PresentedTokenRequirement"/> unless the request's own token was refused.</summary>
public sealed class PresentedTokenAuthorizationHandler : AuthorizationHandler<PresentedTokenRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context,
        PresentedTokenRequirement requirement)
    {
        if (context.Resource is not HttpContext http || !await IsRefusedAsync(http))
            context.Succeed(requirement);
    }

    /// <summary>
    /// Whether <paramref name="http"/> carries a token of its own that the authentication refused, or sends the
    /// <c>Authorization</c> header more than once (<see cref="AuthorizationHeader"/>: no value of it is the client's
    /// credential). The result is the one the authentication middleware computed (a handler authenticates once per
    /// request): no token is validated again.
    /// </summary>
    internal static async Task<bool> IsRefusedAsync(HttpContext http)
    {
        if (JwtInCookieMiddleware.IsCookieToken(http))
            return false;
        var header = AuthorizationHeader.Of(http.Request);
        return header.IsAmbiguous || (header.IsPresent && (await http.AuthenticateAsync()).Failure != null);
    }
}
