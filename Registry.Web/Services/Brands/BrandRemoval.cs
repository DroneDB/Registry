using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;

namespace Registry.Web.Services.Brands;

/// <summary>The end of the brand of a user that is deleted: the brand and its files go, and the subdomain is given up.</summary>
public sealed class BrandRemoval
{
    private readonly RegistryContext _context;
    private readonly BrandAssetStore _files;
    private readonly SiteDirectory _sites;
    private readonly TimeProvider _time;

    public BrandRemoval(RegistryContext context, BrandAssetStore files, SiteDirectory sites, TimeProvider time)
    {
        _context = context;
        _files = files;
        _sites = sites;
        _time = time;
    }

    /// <summary>Removes the brand of <paramref name="ownerId"/>; nothing when they have none.</summary>
    public async Task RemoveAsync(string ownerId, CancellationToken ct = default)
    {
        using var held = await OwnerBrands.Locks.AcquireAsync([OwnerBrands.LockOf(ownerId)], ct);

        var brand = await _context.CustomerBrands.SingleOrDefaultAsync(b => b.OwnerId == ownerId, ct);
        if (brand == null)
            return;

        if (brand.Subdomain != null)
            await SubdomainRules.ReleaseAsync(_context, brand.Subdomain, ownerId, _time.GetUtcNow().UtcDateTime, ct);
        _context.CustomerBrands.Remove(brand);
        await _context.SaveChangesAsync(ct);

        _sites.Invalidate();
        _files.DeleteFolder(BrandAssetStore.KeyOf(brand.Id));
    }
}
