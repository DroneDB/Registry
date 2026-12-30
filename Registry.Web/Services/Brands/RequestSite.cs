using Microsoft.AspNetCore.Http;

namespace Registry.Web.Services.Brands;

/// <summary>
/// The site a request came to, as <c>SiteMiddleware</c> resolved its host: a custom subdomain that is open. Every other
/// request has none.
/// </summary>
/// <param name="BrandId">The brand the site shows.</param>
/// <param name="OwnerId">The owner of the brand.</param>
/// <param name="Origin">The origin of the site.</param>
/// <param name="MainOrigin">The origin of the main address.</param>
public sealed record RequestSite(System.Guid BrandId, string OwnerId, string Origin, string MainOrigin)
{
    /// <summary>The site of the request, or null.</summary>
    public static RequestSite? Of(HttpContext? context) =>
        context?.Items.TryGetValue(typeof(RequestSite), out var site) == true ? (RequestSite?)site : null;

    /// <summary>Says which site the request came to.</summary>
    public void Set(HttpContext context) => context.Items[typeof(RequestSite)] = this;
}
