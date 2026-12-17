using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Managers;

/// <summary>
/// JWT token validation (active/revoked checks).
/// </summary>
public class TokenManager : ITokenManager
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly AuthTokenOptions _appSettings;

    public TokenManager(IHttpContextAccessor httpContextAccessor,
        IOptions<AuthTokenOptions> settings
    )
    {
        _httpContextAccessor = httpContextAccessor;
        _appSettings = settings.Value;
    }

    public bool IsCurrentActiveToken() {
        return IsActive(GetCurrent());
    }

    public bool IsActive(string? token)
    {
        return _appSettings.RevokedTokens?.FirstOrDefault(item => item == token) == null;
    }

    private string? GetCurrent()
    {
        var request = _httpContextAccessor?.HttpContext?.Request;

        if (request == null)
            return null;

        // The options validator refuses to start without a cookie name. A header sent more than once has no token of
        // its own: the authorization refused the request already, unless its endpoint is open to anyone
        var header = AuthorizationHeader.Of(request);
        return header.IsPresent ? header.BearerToken ?? string.Empty : request.Cookies[_appSettings.AuthCookieName!];
    }

}