using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Middlewares;

/// <summary>
/// Turns the auth cookie into the <c>Authorization</c> header of a request that has none, so the JWT bearer scheme
/// reads it. Such a request is marked (<see cref="IsCookieToken"/>): the browser adds the cookie to every request of the
/// page (images, downloads, the sign-in itself), so its token is the session of nobody who asked for it.
/// </summary>
public class JwtInCookieMiddleware : IMiddleware
{
    private readonly AuthTokenOptions _settings;

    private const string AuthorizationHeaderKey = "Authorization";

    // The item of a request whose Authorization header is the auth cookie
    private static readonly object CookieTokenItem = new();

    public JwtInCookieMiddleware(IOptions<AuthTokenOptions> settings)
    {
        _settings = settings.Value;
    }

    /// <summary>Whether the <c>Authorization</c> header of <paramref name="context"/> is the auth cookie, not the client's own.</summary>
    public static bool IsCookieToken(HttpContext context) => context.Items.ContainsKey(CookieTokenItem);

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // The startup validation refuses an empty AuthCookieName
        var cookie = context.Request.Cookies[_settings.AuthCookieName!];

        if (cookie != null && !context.Request.Headers.ContainsKey(AuthorizationHeaderKey))
        {
            context.Request.Headers[AuthorizationHeaderKey] = "Bearer " + cookie;
            context.Items[CookieTokenItem] = true;
        }

        await next.Invoke(context);
    }
}
