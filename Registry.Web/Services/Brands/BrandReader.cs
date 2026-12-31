using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Email;
using Registry.Web.Services.Hub;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Brands;

/// <summary>
/// The brands as other people see them. A brand is shown only while the plan of its owner gives it
/// (<see cref="UserAuthSnapshot.HasBrand"/>) and it has a logo; it is kept when it is not shown. A brand is not a
/// permission: the caller decides who may see what carries it.
/// </summary>
public sealed class BrandReader : IBrandEmails
{
    private readonly RegistryContext _context;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly BrandAssetStore _files;
    private readonly SiteAddresses _addresses;

    public BrandReader(RegistryContext context, IUserAuthSnapshotProvider accounts, BrandAssetStore files,
        SiteAddresses addresses)
    {
        _context = context;
        _accounts = accounts;
        _files = files;
        _addresses = addresses;
    }

    /// <summary>The state of a site: <c>stopped</c> by an administrator, <c>noRight</c> under the plan, or <c>active</c>.</summary>
    public static string SiteState(CustomerBrand brand, UserAuthSnapshot account) =>
        brand.Stopped ? "stopped" : account.HasSite ? "active" : "noRight";

    /// <summary>The brand of the owner that others see, or null.</summary>
    public async Task<BrandDto?> OfAsync(string? ownerId, CancellationToken ct = default) =>
        await ActiveAsync(ownerId, ct) is var (brand, account)
            ? new BrandDto(brand.Id, brand.Name, _files.UrlOf(brand.Id, BrandAssetStore.Logo),
                _files.UrlOf(brand.Id, BrandAssetStore.LogoDark), _files.UrlOf(brand.Id, BrandAssetStore.Icon),
                brand.AccentColor, account.Plan.PoweredBy, AddressOf(brand, account))
            : null;

    /// <summary>The ids of the shown brands of these owners, by owner, with one query for all of them.</summary>
    public async Task<IReadOnlyDictionary<string, Guid>> IdsOfAsync(IReadOnlyCollection<string> ownerIds,
        CancellationToken ct = default)
    {
        var shown = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (!_addresses.BrandsEnabled || ownerIds.Count == 0)
            return shown;

        var brands = await _context.CustomerBrands.AsNoTracking()
            .Where(b => ownerIds.Contains(b.OwnerId))
            .Select(b => new { b.OwnerId, b.Id })
            .ToListAsync(ct);

        foreach (var brand in brands)
            if ((await _accounts.GetAsync(brand.OwnerId)).HasBrand && _files.InfoOf(brand.Id, BrandAssetStore.Logo) != null)
                shown[brand.OwnerId] = brand.Id;

        return shown;
    }

    /// <inheritdoc />
    public async Task<EmailBranding?> OfOwnerAsync(string? ownerId, CancellationToken ct = default)
    {
        if (await ActiveAsync(ownerId, ct) is not var (brand, account))
            return null;

        // The customer's site when there is one, else the main address: e-mail links need an absolute URL
        var url = AddressOf(brand, account) != null ? _addresses.SiteUrl(brand.Subdomain!) : _addresses.MainUrl;
        var logo = _files.UrlOf(brand.Id, BrandAssetStore.LogoMail) is { } path ? HubLinks.Under(url, path) : null;

        return new EmailBranding(brand.Name, url, logo) { AccentColor = brand.AccentColor, SenderName = brand.Name };
    }

    /// <inheritdoc />
    public async Task<EmailBranding?> OfOrganizationsAsync(IReadOnlyCollection<string> orgSlugs,
        CancellationToken ct = default)
    {
        if (!_addresses.BrandsEnabled || orgSlugs.Count == 0)
            return null;

        var slugs = orgSlugs.Distinct(StringComparer.Ordinal).ToList();
        var owners = await _context.Organizations.AsNoTracking()
            .Where(o => slugs.Contains(o.Slug))
            .Select(o => o.OwnerId)
            .ToListAsync(ct);

        // An organization that is gone has an owner nobody knows
        return owners.Count == slugs.Count && owners.Distinct(StringComparer.Ordinal).Count() == 1
            ? await OfOwnerAsync(owners[0], ct)
            : null;
    }

    private string? AddressOf(CustomerBrand brand, UserAuthSnapshot account) =>
        brand.Subdomain != null && SiteState(brand, account) == "active" ? _addresses.SiteOrigin(brand.Subdomain) : null;

    private async Task<(CustomerBrand Brand, UserAuthSnapshot Account)?> ActiveAsync(string? ownerId, CancellationToken ct)
    {
        if (!_addresses.BrandsEnabled || ownerId == null)
            return null;

        var account = await _accounts.GetAsync(ownerId);
        if (!account.HasBrand)
            return null;

        var brand = await _context.CustomerBrands.AsNoTracking().SingleOrDefaultAsync(b => b.OwnerId == ownerId, ct);
        return brand != null && _files.InfoOf(brand.Id, BrandAssetStore.Logo) != null ? (brand, account) : null;
    }
}
