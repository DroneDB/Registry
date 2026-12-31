using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.Brands;

/// <summary>The names of the custom subdomains of this server: its domain, and which names are free.</summary>
public sealed class SubdomainNames
{
    private readonly RegistryContext _context;
    private readonly SiteAddresses _addresses;
    private readonly SiteOptions _options;

    public SubdomainNames(RegistryContext context, SiteAddresses addresses, IOptions<SiteOptions> options)
    {
        _context = context;
        _addresses = addresses;
        _options = options.Value;
    }

    /// <summary>Whether the server has custom subdomains.</summary>
    public bool HasSites => _addresses.BaseDomain != null;

    /// <summary>The host name of the site of <paramref name="name"/>.</summary>
    public string HostOf(string name) => $"{name}.{_addresses.BaseDomain}";

    /// <summary>
    /// Whether the owner may take the name: the server does not keep it, no brand has it, and no other owner gave it up
    /// too recently.
    /// </summary>
    public async Task<bool> IsAvailableAsync(string name, string ownerId, DateTime nowUtc, CancellationToken ct = default) =>
        !SubdomainRules.IsKept(name, _options.ReservedNames) &&
        !string.Equals(HostOf(name), _addresses.MainUrl!.Host, StringComparison.OrdinalIgnoreCase) &&
        // The holder is read before the released names: a release writes both at once
        !await _context.CustomerBrands.AnyAsync(b => b.Subdomain == name, ct) &&
        !await SubdomainRules.IsHeldForAnotherAsync(_context, name, ownerId, nowUtc, ct);
}
