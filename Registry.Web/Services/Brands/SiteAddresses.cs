using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Email;

namespace Registry.Web.Services.Brands;

/// <summary>
/// The addresses of the sites: a custom subdomain is a name under the base domain, on the scheme and the port of the
/// main address (<c>ExternalUrlOverride</c>). Without brands, or without a base domain, there are no sites.
/// </summary>
public sealed class SiteAddresses
{
    public SiteAddresses(IOptions<SiteOptions> sites, IOptions<HttpHostOptions> http)
    {
        ArgumentNullException.ThrowIfNull(sites);
        ArgumentNullException.ThrowIfNull(http);

        BrandsEnabled = sites.Value.Enabled;
        MainUrl = EmailLinks.WebUrl(http.Value.ExternalUrlOverride);

        if (BrandsEnabled && MainUrl != null && !string.IsNullOrWhiteSpace(sites.Value.BaseDomain))
            BaseDomain = sites.Value.BaseDomain.Trim().ToLowerInvariant();
    }

    /// <summary>Whether the server has brands.</summary>
    public bool BrandsEnabled { get; }

    /// <summary>The domain of the custom subdomains, or null when there are no sites.</summary>
    public string? BaseDomain { get; }

    /// <summary>The main address of the server, or null when none is configured.</summary>
    public Uri? MainUrl { get; }

    /// <summary>The origin of <see cref="MainUrl"/>.</summary>
    public string? MainOrigin => MainUrl?.GetLeftPart(UriPartial.Authority);

    /// <summary>The public URL of the site of <paramref name="name"/>, or null when there are no sites.</summary>
    public Uri? SiteUrl(string name) => BaseDomain == null
        ? null
        : new UriBuilder(MainUrl!) { Host = $"{name}.{BaseDomain}" }.Uri;

    /// <summary>The origin of the site of <paramref name="name"/>, or null when there are no sites.</summary>
    public string? SiteOrigin(string name) => SiteUrl(name)?.GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// What a request for <paramref name="host"/> asks for under the base domain (<c>acme</c> of
    /// <c>acme.example.com</c>), or null when the host is not under it or is the main address.
    /// </summary>
    public string? NameOf(HostString host)
    {
        if (BaseDomain == null || string.IsNullOrEmpty(host.Host))
            return null;

        var value = host.Host.TrimEnd('.').ToLowerInvariant();
        if (!value.EndsWith("." + BaseDomain, StringComparison.Ordinal) ||
            string.Equals(value, MainUrl!.Host, StringComparison.OrdinalIgnoreCase))
            return null;

        return value[..^(BaseDomain.Length + 1)];
    }
}
