using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Users;
using System;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Filters;

/// <summary>
/// Authenticates a request that carries HTTP Basic credentials (OGC clients, scripts) as the
/// matching user. It runs as an authorization filter, declared with
/// <see cref="BasicAuthenticationAttribute"/>, so that the user is known before any access check
/// (<c>OgcAuthorizationFilter</c>, the action's own checks). Missing or wrong credentials leave
/// the request anonymous: what an anonymous user may read stays readable, and wrong credentials count against
/// the sign-in attempts of the client address (<see cref="SignInThrottle"/>; beyond them the request is refused with
/// 429 and <c>Retry-After</c>, as the sign-in is). Every 401 these endpoints
/// answer (an anonymous caller denied access, from the error model or a filter) carries the Basic
/// challenge, so OGC clients prompt for credentials; a signed-in caller who lacks access gets a 403
/// without one.
/// </summary>
public class BasicAuthFilter : IAsyncAuthorizationFilter, IAlwaysRunResultFilter
{
    private readonly IUserSessions _sessions;
    private readonly UserManager<User> _userManager;
    private readonly AuthTokenOptions _settings;
    private readonly SignInThrottle _throttle;

    public BasicAuthFilter(IUserSessions sessions, UserManager<User> userManager, IOptions<AuthTokenOptions> settings,
        SignInThrottle throttle)
    {
        _sessions = sessions;
        _throttle = throttle;
        _userManager = userManager;
        _settings = settings.Value;
    }

    private const string Challenge = "Basic realm=\"DroneDB\"";

    public static void SendBasicAuthRequest(HttpResponse response)
    {
        AddChallenge(response);
        response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    /// <summary>
    /// Whether <paramref name="endpoint"/> takes Basic credentials (<see cref="BasicAuthenticationAttribute"/>): every
    /// 401 it answers carries the Basic challenge, also the one of the authorization middleware, which runs before
    /// this filter (<c>RegistryAuthorizationResultHandler</c>).
    /// </summary>
    public static bool AcceptsBasic(Endpoint? endpoint) =>
        endpoint?.Metadata.GetMetadata<BasicAuthenticationAttribute>() != null;

    /// <summary>Runs for every result, including the ProblemDetails of the exception filter.</summary>
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var status = (context.Result as IStatusCodeActionResult)?.StatusCode ?? context.HttpContext.Response.StatusCode;
        if (status == StatusCodes.Status401Unauthorized)
            AddChallenge(context.HttpContext.Response);
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
        // Nothing to do after the result
    }

    /// <summary>Adds the Basic challenge to <paramref name="response"/>, once.</summary>
    public static void AddChallenge(HttpResponse response)
    {
        if (!response.Headers.WWWAuthenticate.ToArray().Contains(Challenge))
            response.Headers.Append(HeaderNames.WWWAuthenticate, Challenge);
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var httpContext = context.HttpContext;
        if (!TryReadCredentials(AuthorizationHeader.Of(httpContext.Request).Value, out var username, out var password))
            return;

        // Credentials are tried only while the address has attempts left; a right password never uses one up
        // (OGC clients send it with every request), a wrong one does
        _throttle.EnsureAllowed(httpContext);
        AuthenticateResponse? res;
        try
        {
            res = await _sessions.Authenticate(username, password);
        }
        catch (RegistryException ex) when (ex is NoActivePlanException or TransientException)
        {
            // Not a wrong password, so no attempt is used up, and the request goes on as anonymous: an OGC client with
            // the credentials of a customer without a plan must still read public datasets
            return;
        }

        if (res == null)
        {
            _throttle.CountAttempt(httpContext);
            return;
        }

        var user = await _userManager.FindByNameAsync(res.Username);
        if (user == null)
            return;
        var isAdmin = await _userManager.IsInRoleAsync(user, ApplicationDbContext.AdminRoleName);

        httpContext.Response.Cookies.Append(_settings.AuthCookieName!, res.Token,
            AuthCookieOptions.For(httpContext.Request));

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.Name, user.Id),
            new Claim(ApplicationDbContext.AdminRoleName.ToLowerInvariant(), isAdmin.ToString())
        ], "authenticated");
        httpContext.User = new ClaimsPrincipal(identity);
    }

    /// <summary>Reads "Basic base64(user:password)"; false for any other or malformed header.</summary>
    public static bool TryReadCredentials(string? header, out string username, out string password)
    {
        username = password = string.Empty;
        var credentials = AuthorizationHeader.Parse(header).BasicCredentials;
        if (string.IsNullOrEmpty(credentials))
            return false;

        string decoded;
        try
        {
            decoded = Encoding.Latin1.GetString(Convert.FromBase64String(credentials));
        }
        catch (FormatException)
        {
            return false;
        }

        var separatorIndex = decoded.IndexOf(':');
        if (separatorIndex < 0)
            return false;

        username = decoded[..separatorIndex];
        password = decoded[(separatorIndex + 1)..];
        return true;
    }
}

/// <summary>
/// Accepts HTTP Basic credentials on a controller or action: runs <see cref="BasicAuthFilter"/>
/// before every other filter (lowest order), so access checks see the authenticated user.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class BasicAuthenticationAttribute : Microsoft.AspNetCore.Mvc.ServiceFilterAttribute
{
    public BasicAuthenticationAttribute() : base(typeof(BasicAuthFilter))
    {
        Order = int.MinValue;
    }
}
