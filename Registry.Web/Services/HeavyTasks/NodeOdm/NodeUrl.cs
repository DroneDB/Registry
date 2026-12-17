using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The URL of a node a user added, in the one form it is stored and compared in: <c>http</c> or <c>https</c>, a host, an
/// optional port, an optional path. The scheme and host are lowercase, the port is left out when it is the scheme's
/// default, and the path has no trailing slash. A URL with a user name, a password, a query or a fragment is no node URL: a
/// token in the URL would end up in the list of nodes, and the node is asked with a query of its own.
/// </summary>
public sealed partial record NodeUrl
{
    /// <summary>The longest canonical URL a node may have (the column of the node row).</summary>
    public const int MaxLength = 400;

    // A canonical URL is never shorter than a third of the text it was made from (an escape of a character is three), so
    // text longer than that cannot be a URL of MaxLength and is not parsed
    private const int MaxInputLength = MaxLength * 3;

    private NodeUrl(string canonical, bool isHttps, string host, int port, bool isDefaultPort)
    {
        Canonical = canonical;
        IsHttps = isHttps;
        Host = host;
        Port = port;
        DisplayHost = isDefaultPort ? FormatHost(host) : $"{FormatHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The URL as it is stored: <c>https://spark1.webodm.net</c>, <c>http://10.0.0.7:3000/odx</c>.</summary>
    public string Canonical { get; }

    /// <summary>Whether the scheme is <c>https</c>.</summary>
    public bool IsHttps { get; }

    /// <summary>The host, lowercase, as a name resolves it (an IPv6 address without brackets, an internationalized name as punycode).</summary>
    public string Host { get; }

    /// <summary>The port, the scheme's default when the URL names none.</summary>
    public int Port { get; }

    /// <summary>
    /// What a user is shown of the URL: the host, with <c>:port</c> when the port is not the scheme's default, and no
    /// scheme, path or token (<c>10.0.0.7:3000</c>, <c>spark1.webodm.net</c>).
    /// </summary>
    public string DisplayHost { get; }

    // The characters of a host name after the conversion of an internationalized one; single labels and underscores are
    // host names on a LAN or in a container network
    [GeneratedRegex("^[a-z0-9]([a-z0-9._-]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    /// <summary>
    /// Parses and canonicalizes <paramref name="input"/> (surrounding blanks are ignored). Returns false when it is not a
    /// URL a node may have: another scheme than http or https, no host, a user name or password, a query, a fragment, a
    /// space or a control character, a port outside 1 to 65535, or a canonical form longer than <see cref="MaxLength"/>.
    /// </summary>
    public static bool TryParse(string? input, [NotNullWhen(true)] out NodeUrl? url)
    {
        url = null;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxInputLength)
            return false;
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || text.IndexOfAny(['?', '#']) >= 0)
            return false;

        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return false;
        var scheme = text[..schemeEnd];
        var isHttps = scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            return false;

        // The user information sits before the last "@" of the authority, which ends at the first "/" or "\"
        var rest = text[(schemeEnd + 3)..];
        var authorityEnd = rest.IndexOfAny(['/', '\\']);
        if ((authorityEnd < 0 ? rest : rest[..authorityEnd]).Contains('@'))
            return false;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != (isHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (uri.Port is < 1 or > 65535)
            return false;

        var host = BareHost(uri);
        if (host.Length == 0 || host.Contains('%'))
            return false;
        if (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) && !HostName().IsMatch(host))
            return false;

        var path = uri.AbsolutePath.TrimEnd('/');
        var canonical = string.Create(CultureInfo.InvariantCulture,
            $"{(isHttps ? "https" : "http")}://{FormatHost(host)}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}{path}");
        if (canonical.Length > MaxLength)
            return false;

        url = new NodeUrl(canonical, isHttps, host, uri.Port, uri.IsDefaultPort);
        return true;
    }

    private static string BareHost(Uri uri) => uri.IdnHost.Trim('[', ']').ToLowerInvariant();

    // An IPv6 address is bracketed wherever a port or a path can follow it
    private static string FormatHost(string host) => host.Contains(':') ? $"[{host}]" : host;
}
