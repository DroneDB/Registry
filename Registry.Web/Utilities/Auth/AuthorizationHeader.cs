using System;
using Microsoft.AspNetCore.Http;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// The <c>Authorization</c> header of a request, as every reader of the Registry reads it (the bearer token, the Basic
/// credentials, the monitor token, the revocation check). A request carries one credential: a request that sends the
/// header more than once is ambiguous (which one would be the client's?), and none of its values is read. The
/// authentication refuses such a request (<see cref="RegistryJwtBearerEvents"/>) as one whose token it does not accept:
/// a 401 with its challenge on every endpoint that checks a sign-in, and never a server error.
/// </summary>
public readonly record struct AuthorizationHeader
{
    private const string BearerScheme = "Bearer";
    private const string BasicScheme = "Basic";

    private AuthorizationHeader(string? value, bool isAmbiguous)
    {
        Value = value;
        IsAmbiguous = isAmbiguous;
    }

    /// <summary>The value of the one header, null when the request has none or more than one.</summary>
    public string? Value { get; }

    /// <summary>Whether the request sends the header more than once.</summary>
    public bool IsAmbiguous { get; }

    /// <summary>Whether the request sends the header at all (once or more).</summary>
    public bool IsPresent => Value != null || IsAmbiguous;

    /// <summary>The token of a <c>Bearer</c> value (the scheme in any case), empty when it has none; null for no header,
    /// another scheme or an ambiguous header.</summary>
    public string? BearerToken => Credentials(BearerScheme);

    /// <summary>The credentials of a <c>Basic</c> value (the scheme in any case), as sent; null for no header, another
    /// scheme or an ambiguous header.</summary>
    public string? BasicCredentials => Credentials(BasicScheme);

    /// <summary>The header of <paramref name="request"/>.</summary>
    public static AuthorizationHeader Of(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers.Authorization;
        return values.Count switch
        {
            0 => default,
            1 => Parse(values[0] ?? string.Empty),
            _ => new AuthorizationHeader(null, true)
        };
    }

    /// <summary>The one header whose value is <paramref name="value"/> (none when null).</summary>
    public static AuthorizationHeader Parse(string? value) => new(value, false);

    // The part after "<scheme> " of the value, trimmed; the scheme alone is an empty credential
    private string? Credentials(string scheme)
    {
        if (Value == null || !Value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return null;
        if (Value.Length == scheme.Length)
            return string.Empty;
        return char.IsWhiteSpace(Value[scheme.Length]) ? Value[scheme.Length..].Trim() : null;
    }
}
