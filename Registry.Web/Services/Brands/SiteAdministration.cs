using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;

namespace Registry.Web.Services.Brands;

/// <summary>The sites for the administrators of the server: all of them, with their stop and start.</summary>
public sealed class SiteAdministration
{
    private readonly IAuthManager _authManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly RegistryContext _context;
    private readonly SiteAddresses _addresses;
    private readonly SiteDirectory _sites;
    private readonly AccountActivityLog _activity;
    private readonly TimeProvider _time;

    public SiteAdministration(IAuthManager authManager, IUserAuthSnapshotProvider accounts, RegistryContext context,
        SiteAddresses addresses, SiteDirectory sites, AccountActivityLog activity, TimeProvider time)
    {
        _authManager = authManager;
        _accounts = accounts;
        _context = context;
        _addresses = addresses;
        _sites = sites;
        _activity = activity;
        _time = time;
    }

    /// <summary>Every custom subdomain, by name.</summary>
    public async Task<IReadOnlyList<SiteDto>> ListAsync(CancellationToken ct = default)
    {
        EnsureEnabled();

        var brands = await _context.CustomerBrands.AsNoTracking()
            .Where(b => b.Subdomain != null)
            .OrderBy(b => b.Subdomain)
            .ToListAsync(ct);
        var sites = new List<SiteDto>(brands.Count);
        foreach (var brand in brands)
        {
            var account = await _accounts.GetAsync(brand.OwnerId);
            sites.Add(new SiteDto(brand.Id, brand.Subdomain!, _addresses.SiteOrigin(brand.Subdomain!), account.UserName,
                brand.Name, BrandReader.SiteState(brand, account),
                DateTime.SpecifyKind(brand.UpdatedAtUtc, DateTimeKind.Utc)));
        }

        return sites;
    }

    /// <summary>Stops or starts the site of the brand <paramref name="id"/>. A stop stays when the name changes.</summary>
    /// <exception cref="NotFoundException">There is no such brand.</exception>
    public async Task SetStoppedAsync(Guid id, bool stopped, CancellationToken ct = default)
    {
        EnsureEnabled();

        var owner = await _context.CustomerBrands.Where(b => b.Id == id).Select(b => b.OwnerId)
            .SingleOrDefaultAsync(ct) ?? throw new NotFoundException("There is no such site");

        // With the changes of the owner, one at a time
        using var held = await OwnerBrands.Locks.AcquireAsync([OwnerBrands.LockOf(owner)], ct);

        var brand = await _context.CustomerBrands.SingleAsync(b => b.Id == id, ct);
        if (brand.Stopped == stopped)
            return;

        brand.Stopped = stopped;
        brand.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;
        _activity.Add(brand.OwnerId, null, (await _authManager.GetRequiredCurrentUser()).RequiredUserName(),
            stopped ? ActivityActions.SiteStopped : ActivityActions.SiteStarted, brand.Subdomain ?? brand.Name);
        await _context.SaveChangesAsync(ct);

        _sites.Invalidate();
    }

    private void EnsureEnabled()
    {
        if (!_addresses.BrandsEnabled)
            throw new NotFoundException("This server has no brands");
    }
}
