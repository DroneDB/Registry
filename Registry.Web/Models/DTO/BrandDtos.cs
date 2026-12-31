using System;

namespace Registry.Web.Models.DTO;

/// <summary>A brand as other people see it: in the root entry of a dataset, in an invitation and on a site.</summary>
/// <param name="Id">Id of the brand.</param>
/// <param name="Name">The name of the customer.</param>
/// <param name="LogoUrl">The logo, relative to the server, with its version.</param>
/// <param name="LogoDarkUrl">The logo for the dark theme, or null.</param>
/// <param name="IconUrl">The icon, or null.</param>
/// <param name="AccentColor">The accent colour, as <c>#rrggbb</c>.</param>
/// <param name="PoweredBy">The pages say which software runs them.</param>
/// <param name="Address">The origin of the customer's site, or null.</param>
public sealed record BrandDto(Guid Id, string Name, string? LogoUrl, string? LogoDarkUrl, string? IconUrl,
    string AccentColor, bool PoweredBy, string? Address);

/// <summary>The brand of the signed-in owner; before the first save the values are null and the version is 0.</summary>
/// <param name="Name">The name.</param>
/// <param name="AccentColor">The accent colour.</param>
/// <param name="Version">What a change of the name or the colour sends back.</param>
/// <param name="LogoUrl">The logo, or null.</param>
/// <param name="LogoDarkUrl">The logo for the dark theme, or null.</param>
/// <param name="IconUrl">The icon, or null.</param>
/// <param name="LogoMailUrl">The logo of the e-mails, or null.</param>
/// <param name="Plan">What the plan of the owner gives.</param>
/// <param name="Subdomain">The custom subdomain, or null.</param>
/// <param name="BaseDomain">The domain of the custom subdomains; null when there are none.</param>
public sealed record OwnerBrandDto(string? Name, string? AccentColor, int Version, string? LogoUrl,
    string? LogoDarkUrl, string? IconUrl, string? LogoMailUrl, BrandPlanDto Plan, OwnerSubdomainDto? Subdomain,
    string? BaseDomain);

/// <summary>What the plan of an owner gives to a brand.</summary>
/// <param name="Branding">The plan includes a brand.</param>
/// <param name="Subdomain">The plan includes a custom subdomain.</param>
/// <param name="Trial">The plan is a trial: the brand is not shown to others and no name can be set yet.</param>
/// <param name="PoweredBy">Shared pages say which software runs them.</param>
public sealed record BrandPlanDto(bool Branding, bool Subdomain, bool Trial, bool PoweredBy);

/// <summary>The custom subdomain of the signed-in owner.</summary>
/// <param name="Name">The name under the base domain.</param>
/// <param name="Address">The origin of the site, or null when the server has no base domain.</param>
/// <param name="State"><c>active</c>, <c>stopped</c> or <c>noRight</c>.</param>
public sealed record OwnerSubdomainDto(string Name, string? Address, string State);

/// <summary>The answer of the upload of a file of a brand: where the file is now.</summary>
/// <param name="Url">The file, relative to the server.</param>
public sealed record BrandFileDto(string? Url);

/// <summary>A site, as the administrators of the server see it.</summary>
/// <param name="Id">Id of the brand.</param>
/// <param name="Name">The name under the base domain.</param>
/// <param name="Address">The origin of the site, or null when the server has no base domain.</param>
/// <param name="Customer">User name of the owner, or null when the user is gone.</param>
/// <param name="BrandName">The name of the brand.</param>
/// <param name="State"><c>active</c>, <c>stopped</c> or <c>noRight</c>.</param>
/// <param name="ChangedAt">When the brand or its site last changed (UTC).</param>
public sealed record SiteDto(Guid Id, string Name, string? Address, string? Customer, string BrandName, string State,
    DateTime ChangedAt);

/// <summary>A change of the name and the accent colour of a brand.</summary>
public sealed record BrandRequestDto
{
    /// <summary>The name, 1 to 100 characters.</summary>
    public string? Name { get; init; }

    /// <summary>The accent colour, as <c>#rrggbb</c>.</summary>
    public string? AccentColor { get; init; }

    /// <summary>The version that was read; 0 before the first save.</summary>
    public int Version { get; init; }
}

/// <summary>A custom subdomain to take.</summary>
public sealed record SubdomainRequestDto
{
    /// <summary>The name under the base domain.</summary>
    public string? Name { get; init; }
}

/// <summary>A stop or a start of a site.</summary>
public sealed record SiteStateRequestDto
{
    /// <summary>Whether the site is stopped.</summary>
    public bool Stopped { get; init; }
}
