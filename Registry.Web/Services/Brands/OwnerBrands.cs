using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Objects;
using Registry.Web.Services.OrganizationAssets;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;

namespace Registry.Web.Services.Brands;

/// <summary>The signed-in owner of a brand, as the checks found them.</summary>
public sealed record BrandOwner(User User, UserAuthSnapshot Account);

/// <summary>A file of a brand ready to be sent.</summary>
/// <param name="Path">Where it is.</param>
/// <param name="MediaType">The type its content has.</param>
/// <param name="Info">Its state on the disk.</param>
/// <param name="Shown">The brand is shown to others; otherwise only its owner gets the file.</param>
public sealed record BrandFile(string Path, string MediaType, FileInfo Info, bool Shown)
{
    /// <summary>What the URL of the file names: it changes when the file is replaced.</summary>
    public string Version => OrganizationLogoLinks.VersionOf(Info);
}

/// <summary>
/// The brand of the signed-in owner: the name, the colour and the files. A plan without branding keeps the brand and
/// takes no change of it.
/// </summary>
public sealed partial class OwnerBrands
{
    /// <summary>The largest file of a brand, in bytes: the rule of the logo of an organization.</summary>
    public const int MaxFileBytes = OrganizationLogos.MaxBytes;

    private const string OwnersOnly = "Only the owner of organizations can set a brand";
    private const string NoBranding = "Your plan does not include a brand";
    private const string NoSavedBrand = "Save the name of your brand first";
    private const string NoFile = "There is no such file";

    // One change of one brand at a time on this host: what a change checks (a logo, a name) stays so until it is written
    internal static readonly KeyedAsyncLock Locks = new();

    private readonly IAuthManager _authManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly RegistryContext _context;
    private readonly BrandAssetStore _files;
    private readonly SiteAddresses _addresses;
    private readonly AccountActivityLog _activity;
    private readonly TimeProvider _time;

    public OwnerBrands(IAuthManager authManager, IUserAuthSnapshotProvider accounts, RegistryContext context,
        BrandAssetStore files, SiteAddresses addresses, AccountActivityLog activity, TimeProvider time)
    {
        _authManager = authManager;
        _accounts = accounts;
        _context = context;
        _files = files;
        _addresses = addresses;
        _activity = activity;
        _time = time;
    }

    [GeneratedRegex(@"^#[0-9a-fA-F]{6}\z")]
    private static partial Regex HexColor();

    internal static string LockOf(string ownerId) => "brand:" + ownerId;

    internal bool HasLogo(CustomerBrand brand) => _files.InfoOf(brand.Id, BrandAssetStore.Logo) != null;

    // The refusal of the signed-in caller: 401 without a session, else 403
    internal Task<ForbiddenException> RefusalAsync(string message) => _authManager.RefusalAsync(message);

    /// <summary>
    /// The signed-in user, who must own organizations and have service.
    /// </summary>
    /// <exception cref="NotFoundException">The server has no brands.</exception>
    public async Task<BrandOwner> RequireOwnerAsync(CancellationToken ct = default)
    {
        EnsureEnabled();

        var user = await _authManager.GetRequiredCurrentUser();
        var account = await _accounts.GetAsync(user.Id);

        if (!account.HasService || !await _context.Organizations.AnyAsync(o => o.OwnerId == user.Id, ct))
            throw await _authManager.RefusalAsync(OwnersOnly);

        return new BrandOwner(user, account);
    }

    /// <summary>The brand of the owner, what the plan gives and the custom subdomain.</summary>
    public async Task<OwnerBrandDto> GetAsync(CancellationToken ct = default) =>
        await ToDtoAsync(await RequireOwnerAsync(ct), ct);

    internal async Task<OwnerBrandDto> ToDtoAsync(BrandOwner owner, CancellationToken ct)
    {
        var brand = await _context.CustomerBrands.AsNoTracking()
            .SingleOrDefaultAsync(b => b.OwnerId == owner.User.Id, ct);
        var plan = owner.Account.Plan;

        string? UrlOf(string file) => brand == null ? null : _files.UrlOf(brand.Id, file);

        return new OwnerBrandDto(brand?.Name, brand?.AccentColor, brand?.Version ?? 0, UrlOf(BrandAssetStore.Logo),
            UrlOf(BrandAssetStore.LogoDark), UrlOf(BrandAssetStore.Icon), UrlOf(BrandAssetStore.LogoMail),
            new BrandPlanDto(plan.Branding, plan.Subdomain, plan.Trial, plan.PoweredBy),
            brand?.Subdomain is { } name
                ? new OwnerSubdomainDto(name, _addresses.SiteOrigin(name), BrandReader.SiteState(brand, owner.Account))
                : null,
            _addresses.BaseDomain);
    }

    /// <summary>Sets the name and the accent colour.</summary>
    /// <exception cref="CodedRefusalException">The brand changed since <see cref="BrandRequestDto.Version"/> was read.</exception>
    public async Task<OwnerBrandDto> SaveAsync(BrandRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var owner = await RequireBrandingAsync(ct);
        var name = ValidName(request.Name);
        var color = request.AccentColor != null && HexColor().IsMatch(request.AccentColor)
            ? request.AccentColor.ToLowerInvariant()
            : throw new InvalidFieldException("accentColor", "Enter a colour as # and six characters, such as #0f766e");

        using (await Locks.AcquireAsync([LockOf(owner.User.Id)], ct))
        {
            var brand = await FindAsync(owner, ct);
            if ((brand?.Version ?? 0) != request.Version)
                throw OldVersion();

            var actor = owner.User.RequiredUserName();
            var isNew = brand == null;
            if (brand == null)
                _context.CustomerBrands.Add(brand = new CustomerBrand
                {
                    Id = Guid.NewGuid(), OwnerId = owner.User.Id, Name = "", AccentColor = "",
                    CreatedAtUtc = Now
                });

            var changed = false;
            if (brand.Name != name)
            {
                Record(owner, actor, "name", isNew ? null : brand.Name, name);
                brand.Name = name;
                changed = true;
            }

            if (brand.AccentColor != color)
            {
                Record(owner, actor, "accentColor", isNew ? null : brand.AccentColor, color);
                brand.AccentColor = color;
                changed = true;
            }

            if (changed)
            {
                brand.Version++;
                await SaveBrandAsync(brand, isNew, ct);
            }
        }

        return await ToDtoAsync(owner, ct);
    }

    /// <summary>Stores a file of the brand, replacing the one it has.</summary>
    /// <exception cref="NotFoundException">No such file, or no brand is saved yet.</exception>
    /// <exception cref="BadRequestException">Not an image of the types the file takes.</exception>
    public async Task<BrandFileDto> SetFileAsync(string file, byte[] content, CancellationToken ct = default)
    {
        EnsureFile(file);
        var owner = await RequireBrandingAsync(ct);

        var image = OrganizationImage.Inspect(content, MaxFileBytes);
        if (file == BrandAssetStore.LogoMail && image.Extension != "png")
            throw new BadRequestException("The logo for e-mails must be a PNG image");

        using (await Locks.AcquireAsync([LockOf(owner.User.Id)], ct))
        {
            var brand = await FindAsync(owner, ct) ?? throw new NotFoundException(NoSavedBrand);
            var key = BrandAssetStore.KeyOf(brand.Id);

            // The PNG of e-mails is drawn from the logo: it is sent again after it, and an old one must not stay
            if (file == BrandAssetStore.Logo)
                _files.Remove(key, BrandAssetStore.LogoMail);
            _files.Save(key, file, image.Content, replace: true);

            if (file != BrandAssetStore.LogoMail)
                Record(owner, owner.User.RequiredUserName(), file, null, file);
            await SaveBrandAsync(brand, false, ct);

            return new BrandFileDto(_files.UrlOf(brand.Id, file));
        }
    }

    /// <summary>Removes a file of the brand; nothing when it has none. Without its logo a brand is not shown.</summary>
    /// <exception cref="NotFoundException">No such file, or no brand is saved yet.</exception>
    /// <exception cref="CodedRefusalException">The logo, while the brand has a custom subdomain.</exception>
    public async Task RemoveFileAsync(string file, CancellationToken ct = default)
    {
        EnsureFile(file);
        var owner = await RequireBrandingAsync(ct);

        using (await Locks.AcquireAsync([LockOf(owner.User.Id)], ct))
        {
            var brand = await FindAsync(owner, ct) ?? throw new NotFoundException(NoSavedBrand);
            if (file == BrandAssetStore.Logo && brand.Subdomain != null)
                throw Incomplete("Remove your custom subdomain first. A site needs a logo");

            var key = BrandAssetStore.KeyOf(brand.Id);
            var existed = _files.InfoOf(brand.Id, file) != null;
            _files.Remove(key, file);
            if (file == BrandAssetStore.Logo)
                _files.Remove(key, BrandAssetStore.LogoMail);

            if (!existed)
                return;

            if (file != BrandAssetStore.LogoMail)
                Record(owner, owner.User.RequiredUserName(), file, file, null);
            await SaveBrandAsync(brand, false, ct);
        }
    }

    /// <summary>
    /// A file of a brand, for anyone while the brand is shown, and for its owner at any time (the preview).
    /// </summary>
    /// <exception cref="NotFoundException">No such brand or file, or the caller may not see it.</exception>
    public async Task<BrandFile> OpenFileAsync(Guid brandId, string file, CancellationToken ct = default)
    {
        EnsureEnabled();
        EnsureFile(file);

        var brand = await _context.CustomerBrands.AsNoTracking().SingleOrDefaultAsync(b => b.Id == brandId, ct)
                    ?? throw new NotFoundException(NoFile);

        var shown = (await _accounts.GetAsync(brand.OwnerId)).HasBrand &&
                    _files.InfoOf(brand.Id, BrandAssetStore.Logo) != null;
        if (!shown && (await _authManager.GetCurrentUser())?.Id != brand.OwnerId)
            throw new NotFoundException(NoFile);

        var info = _files.InfoOf(brand.Id, file) ?? throw new NotFoundException(NoFile);
        var head = _files.ReadHead(BrandAssetStore.KeyOf(brand.Id), file, OrganizationImage.SniffBytes)
                   ?? throw new NotFoundException(NoFile);

        return new BrandFile(info.FullName, OrganizationImage.MediaTypeOfContent(head), info, shown);
    }

    /// <summary>The brand of the owner, to change; null before the first save.</summary>
    internal Task<CustomerBrand?> FindAsync(BrandOwner owner, CancellationToken ct) =>
        _context.CustomerBrands.SingleOrDefaultAsync(b => b.OwnerId == owner.User.Id, ct);

    // Saves the change of a brand: a change of another host since it was read is told as an old version
    private async Task SaveBrandAsync(CustomerBrand brand, bool isNew, CancellationToken ct)
    {
        brand.UpdatedAtUtc = Now;

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw OldVersion();
        }
        catch (DbUpdateException) when (isNew)
        {
            // Another first save of this owner's brand came first
            throw OldVersion();
        }
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void Record(BrandOwner owner, string actor, string target, string? oldValue, string? newValue) =>
        _activity.Add(owner.User.Id, null, actor, ActivityActions.BrandChanged, target, oldValue, newValue);

    private async Task<BrandOwner> RequireBrandingAsync(CancellationToken ct)
    {
        var owner = await RequireOwnerAsync(ct);
        if (!owner.Account.Plan.Branding)
            throw await _authManager.RefusalAsync(NoBranding);

        return owner;
    }

    private void EnsureEnabled()
    {
        if (!_addresses.BrandsEnabled)
            throw new NotFoundException("This server has no brands");
    }

    private static void EnsureFile(string file)
    {
        if (!BrandAssetStore.IsFile(file))
            throw new NotFoundException(NoFile);
    }

    // The name is written in pages, e-mails and their headers: one line, no control character
    private static string ValidName(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length is 0 or > CustomerBrand.NameMaxLength || trimmed.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new InvalidFieldException("name",
                $"Enter a name of 1 to {CustomerBrand.NameMaxLength} characters on one line");

        return trimmed;
    }

    internal static CodedRefusalException Incomplete(string message) =>
        new(StatusCodes.Status409Conflict, "brandIncomplete", message);

    internal static CodedRefusalException OldVersion() => new(StatusCodes.Status409Conflict, "oldVersion",
        "The brand changed after you opened it: reload it");
}
