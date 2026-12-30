using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Middlewares;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Teams;

/// <summary>Who accepts an invitation, as far as the credentials of the request tell.</summary>
/// <param name="User">The user of this server, or null when there is none yet.</param>
/// <param name="UserName">The user name; empty for a local account that is still to be named.</param>
/// <param name="Address">The address of the account, or null when it has none.</param>
/// <param name="Answer">What the login provider said of a password it accepted; null for a session and a new local account.</param>
/// <param name="NewPassword">The password of a local account that is to be made; else null.</param>
public sealed record InvitedPerson(User? User, string UserName, string? Address, LoginResultDto? Answer,
    string? NewPassword);

/// <summary>
/// The first part of an acceptance: the password of a new account, the credentials of an existing one, or the session.
/// Nothing is written on this server; only the account service of a website makes its account.
/// </summary>
public sealed class InvitationSignIn
{
    private readonly UserManager<User> _userManager;
    private readonly ILoginManager _loginManager;
    private readonly InvitedAccounts _newAccounts;
    private readonly UserProvisioning _provisioning;
    private readonly IAuthManager _authManager;
    private readonly SignInThrottle _throttle;
    private readonly IdentityProviderOptions _identity;

    public InvitationSignIn(UserManager<User> userManager, ILoginManager loginManager, InvitedAccounts newAccounts,
        UserProvisioning provisioning, IAuthManager authManager, SignInThrottle throttle,
        IOptions<IdentityProviderOptions> identity)
    {
        _userManager = userManager;
        _loginManager = loginManager;
        _newAccounts = newAccounts;
        _provisioning = provisioning;
        _authManager = authManager;
        _throttle = throttle;
        _identity = identity.Value;
    }

    private bool IsLocal => !_identity.LdapEnabled && !_identity.ExternalAuthEnabled;

    /// <summary>
    /// The user of the session of the request, or null. Only a token that the client sends itself counts: the cookie
    /// goes with every request of the browser, whoever made it send one.
    /// </summary>
    public async Task<User?> SessionUserAsync(HttpContext http) =>
        JwtInCookieMiddleware.IsCookieToken(http) ? null : await _authManager.GetCurrentUser();

    /// <summary>
    /// Who accepts with <paramref name="request"/>: a new account when it has a new password, else the account of its
    /// credentials, else that of <paramref name="session"/>.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="email">The invited address.</param>
    /// <param name="session">The user of the session, or null.</param>
    /// <param name="http">The request, for the limit of attempts of its address.</param>
    public async Task<InvitedPerson> IdentifyAsync(AcceptInvitationRequestDto request, string email, User? session,
        HttpContext http)
    {
        if (request.NewPassword != null)
            return await NewAccountAsync(request.NewPassword, email, http);

        if (!string.IsNullOrWhiteSpace(request.Username) && !string.IsNullOrEmpty(request.Password))
            return await CredentialsAsync(request.Username.Trim(), request.Password, http);

        if (session == null)
            throw new UnauthorizedException("Sign in to accept the invitation");

        return new InvitedPerson(session, session.RequiredUserName(), session.Email, null, null);
    }

    private async Task<InvitedPerson> NewAccountAsync(string password, string email, HttpContext http)
    {
        if (_identity.LdapEnabled)
            throw new BadRequestException("The accounts of this server are those of its directory: sign in with yours");

        _newAccounts.EnsurePassword(password);
        _throttle.CountAttempt(http);

        if (IsLocal)
            return await _newAccounts.UsersWithAddressAsync(email) is []
                ? new InvitedPerson(null, "", email, null, password)
                : throw InvitationRefusals.AccountExists();

        var userName = await _newAccounts.CreateWebsiteAccountAsync(email, password);

        // The service made the account: its own answer about it is what a sign-in would store
        var answer = await CheckPasswordAsync(userName, password);
        return new InvitedPerson(null, userName, email, answer, null);
    }

    private async Task<InvitedPerson> CredentialsAsync(string typedName, string password, HttpContext http)
    {
        _throttle.CountAttempt(http);

        // A local account has no sign-in by address; here the person has the address from the invitation
        if (IsLocal && await _userManager.FindByNameAsync(typedName) == null &&
            await _newAccounts.UsersWithAddressAsync(typedName) is [var owner])
            typedName = owner.RequiredUserName();

        var answer = await CheckPasswordAsync(typedName, password);
        var userName = await _provisioning.PasswordSignInNameAsync(typedName, answer);
        var user = await _userManager.FindByNameAsync(userName);

        var sent = _loginManager.Capabilities.ManagesProfileExternally
            ? (answer.Metadata?.SafeGetValue(MagicStrings.EmailKey) as string)?.Trim()
            : null;

        return new InvitedPerson(user, user?.RequiredUserName() ?? userName,
            string.IsNullOrEmpty(sent) ? user?.Email : sent, answer, null);
    }

    // A refusal of the provider, a blocked account included, is one answer
    private async Task<LoginResultDto> CheckPasswordAsync(string userName, string password)
    {
        var answer = await _loginManager.CheckAccess(userName, password);
        return answer.Success ? answer : throw new UnauthorizedException("Unauthorized", noRetry: false);
    }
}
