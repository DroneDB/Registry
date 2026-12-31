using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Users;

/// <summary>Sign-in: the credentials or the external token are checked by the login provider, an account without a plan and without a team is refused, the user is provisioned on a first login, a deactivated user is refused, a JWT is issued.</summary>
public interface IUserSessions
{
    /// <summary>
    /// The session of the user who signs in as <paramref name="userName"/> (the typed name: a username, or an e-mail
    /// address the provider accepts), or null when the provider refuses them or they are deactivated.
    /// </summary>
    Task<AuthenticateResponse?> Authenticate(string userName, string password);

    /// <summary>The session of the holder of an external provider's <paramref name="token"/> (external auth only), or null.</summary>
    Task<AuthenticateResponse?> Authenticate(string token);

    /// <summary>A new token for the current user.</summary>
    Task<AuthenticateResponse> Refresh();
}

/// <summary>Default <see cref="IUserSessions"/> (out of <c>UsersManager</c>).</summary>
public sealed class UserSessions : IUserSessions
{
    private readonly ILoginManager _loginManager;
    private readonly UserManager<User> _userManager;
    private readonly UserProvisioning _provisioning;
    private readonly JwtTokenIssuer _tokens;
    private readonly IAuthManager _authManager;
    private readonly ILogger<UserSessions> _logger;
    private readonly UserPlans _plans;

    public UserSessions(ILoginManager loginManager, UserManager<User> userManager, UserProvisioning provisioning, JwtTokenIssuer tokens, IAuthManager authManager, UserPlans plans, ILogger<UserSessions> logger)
    {
        _plans = plans;
        _loginManager = loginManager;
        _userManager = userManager;
        _provisioning = provisioning;
        _tokens = tokens;
        _authManager = authManager;
        _logger = logger;
    }

    /// <summary>Shorthand accessor for the active provider's capability descriptor.</summary>
    private AuthProviderCapabilities Caps => _loginManager.Capabilities;

    public async Task<AuthenticateResponse?> Authenticate(string userName, string password)
    {
        var res = await _loginManager.CheckAccess(userName, password);

        if (!res.Success)
            return null;

        return await SignInAsync(await _provisioning.PasswordSignInNameAsync(userName, res), res, password);
    }

    public async Task<AuthenticateResponse?> Authenticate(string token)
    {
        // The local accounts and a directory refuse every token themselves
        var res = await _loginManager.CheckAccess(token);

        // A provider that accepts the token but names no user cannot sign anyone in
        if (!res.Success || string.IsNullOrEmpty(res.UserName))
            return null;

        return await SignInAsync(res.UserName, res);
    }

    /// <summary>
    /// The session of the user <paramref name="userName"/> the provider has accepted: refused when the answer says that
    /// the account has no plan and it is in no team, created on a first login, refused when deactivated, and then it
    /// takes the profile the provider sends.
    /// </summary>
    /// <param name="password">The password of a password sign-in; null for a token.</param>
    private async Task<AuthenticateResponse?> SignInAsync(string userName, LoginResultDto res, string? password = null)
    {
        var user = await _userManager.FindByNameAsync(userName);

        // The answer of the provider decides before a user is created or changed
        var plan = _plans.Received(userName, res.Metadata);
        if (plan.State == PlanState.None)
            await _plans.EnsureMaySignInWithoutPlanAsync(user, res.Metadata);

        // Create user if not exists because login manager has greenlit us.
        user ??= await _provisioning.CreateFromSignInAsync(new User { UserName = userName }, password, Caps,
            ownOrganization: plan.State != PlanState.None);

        // Deny access to deactivated accounts. External providers (LDAP/Remote) authorize the bind
        // even after a user is deactivated locally, so this guard - placed before SyncRoles, which
        // would otherwise strip the Deactivated role - is what actually enforces the deactivation.
        if (await _userManager.IsInRoleAsync(user, ApplicationDbContext.DeactivatedRoleName))
        {
            _logger.LogWarning("Authentication denied: user {UserName} is deactivated", user.UserName);
            return null;
        }

        await _provisioning.SyncFromProviderAsync(user, res.Metadata, Caps.ManagesProfileExternally, res.AskedAt);

        // A user who has a plan has an own organization. The stored plan can be newer than the one of the answer
        if (AccountPlan.Stored(user.Metadata).State == PlanState.Active)
            await _plans.EnsureOwnOrganizationAsync(user);

        // Authentication successful so generate jwt token
        return await _tokens.SessionAsync(user);
    }

    public async Task<AuthenticateResponse> Refresh()
    {
        var user = await _authManager.GetCurrentUser();

        if (user == null || !await _authManager.CanRefreshToken(user))
            throw new UnauthorizedException("User cannot refresh token");

        return await _tokens.SessionAsync(user);
    }
}
