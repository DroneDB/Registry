using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Email.Templates;
using Registry.Web.Services.Teams;

namespace Registry.Web.Services.Brands;

/// <summary>
/// The custom subdomain of the signed-in owner: set, change and remove. A given-up name is kept from others for a year,
/// and every new name is told to the administrators of the server, who can see a name that imitates somebody.
/// </summary>
public sealed class OwnerSubdomains
{
    private const string NotAvailableMessage = "This name is not available";

    private readonly OwnerBrands _brands;
    private readonly RegistryContext _context;
    private readonly SubdomainNames _names;
    private readonly SiteDirectory _sites;
    private readonly AccountActivityLog _activity;
    private readonly SubdomainNotice _notice;
    private readonly TimeProvider _time;

    public OwnerSubdomains(OwnerBrands brands, RegistryContext context, SubdomainNames names, SiteDirectory sites,
        AccountActivityLog activity, SubdomainNotice notice, TimeProvider time)
    {
        _brands = brands;
        _context = context;
        _names = names;
        _sites = sites;
        _activity = activity;
        _notice = notice;
        _time = time;
    }

    /// <summary>Takes the name, in place of the one the brand has.</summary>
    /// <exception cref="InvalidFieldException">Not a name a subdomain can have.</exception>
    /// <exception cref="CodedRefusalException">The name is not available, or the brand has no name or logo yet.</exception>
    public async Task<OwnerBrandDto> SetAsync(string? name, CancellationToken ct = default)
    {
        var owner = await RequireOwnerAsync(ct);
        if (!owner.Account.Plan.Branding || !owner.Account.Plan.Subdomain)
            throw await _brands.RefusalAsync("Your plan does not include a custom subdomain");
        if (owner.Account.Plan.Trial)
            throw await _brands.RefusalAsync("A custom subdomain is available after your first payment");

        var wanted = name?.Trim().ToLowerInvariant() ?? "";
        if (!SubdomainRules.IsValid(wanted))
            throw new InvalidFieldException("name",
                "Use 3 to 63 letters (a to z), digits and hyphens, with a letter or a digit at both ends, and no two " +
                "hyphens as the third and fourth characters");

        var ownerId = owner.User.Id;
        CustomerBrand brand;
        using (await OwnerBrands.Locks.AcquireAsync([OwnerBrands.LockOf(ownerId), "subdomain:" + wanted], ct))
        {
            brand = await _brands.FindAsync(owner, ct) is { } found && _brands.HasLogo(found)
                ? found
                : throw OwnerBrands.Incomplete("Save a name and a logo first");

            if (brand.Subdomain == wanted)
                return await _brands.ToDtoAsync(owner, ct);

            var now = _time.GetUtcNow().UtcDateTime;

            if (!await _names.IsAvailableAsync(wanted, ownerId, now, ct))
                throw NotAvailable();

            var previous = brand.Subdomain;
            if (previous != null)
                await SubdomainRules.ReleaseAsync(_context, previous, ownerId, now, ct);
            await SubdomainRules.TakeAsync(_context, wanted, ct);

            brand.Subdomain = wanted;
            brand.UpdatedAtUtc = now;
            _activity.Add(ownerId, null, owner.User.RequiredUserName(), ActivityActions.SubdomainSet, wanted, previous,
                wanted);

            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw OwnerBrands.OldVersion();
            }
            catch (DbUpdateException)
            {
                // Another host gave the name to somebody since the check
                throw NotAvailable();
            }
        }

        _sites.Invalidate();
        await _notice.TellAsync(
            new SubdomainSetEmailModel(_names.HostOf(wanted), owner.User.RequiredUserName(), brand.Name), ct);

        return await _brands.ToDtoAsync(owner, ct);
    }

    /// <summary>Gives the name up; nothing when the brand has none. Every address with it stops at once.</summary>
    public async Task RemoveAsync(CancellationToken ct = default)
    {
        var owner = await RequireOwnerAsync(ct);

        using (await OwnerBrands.Locks.AcquireAsync([OwnerBrands.LockOf(owner.User.Id)], ct))
        {
            if (await _brands.FindAsync(owner, ct) is not { Subdomain: { } name } brand)
                return;

            var now = _time.GetUtcNow().UtcDateTime;
            await SubdomainRules.ReleaseAsync(_context, name, owner.User.Id, now, ct);
            brand.Subdomain = null;
            brand.UpdatedAtUtc = now;
            _activity.Add(owner.User.Id, null, owner.User.RequiredUserName(), ActivityActions.SubdomainRemoved, name,
                name);
            await _context.SaveChangesAsync(ct);
        }

        _sites.Invalidate();
    }

    private async Task<BrandOwner> RequireOwnerAsync(CancellationToken ct)
    {
        var owner = await _brands.RequireOwnerAsync(ct);

        return !_names.HasSites
            ? throw new NotFoundException("This server has no custom subdomains")
            : owner;
    }

    private static CodedRefusalException NotAvailable() =>
        new(StatusCodes.Status409Conflict, "nameNotAvailable", NotAvailableMessage);
}
