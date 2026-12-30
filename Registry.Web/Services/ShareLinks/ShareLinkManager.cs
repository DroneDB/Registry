using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.ShareLinks;

/// <summary>
/// The share links of a dataset for those who may edit it (<see cref="PermissionMatrix.DatasetEdit"/>): list, create,
/// change and delete. Every change names the version it read and is refused (409) when it is no longer the stored one.
/// A change or deletion takes effect on the next request of this process (<see cref="ShareLinkCache"/>).
/// </summary>
public sealed class ShareLinkManager
{
    // Two creations of one dataset count its links one after the other
    private static readonly KeyedAsyncLock Creations = new();

    private readonly RegistryContext _context;
    private readonly IDatasetAccessResolver _access;
    private readonly IAuthManager _authManager;
    private readonly ShareLinkPasswords _passwords;
    private readonly ShareLinkCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<ShareLinkManager> _logger;

    public ShareLinkManager(RegistryContext context, IDatasetAccessResolver access, IAuthManager authManager,
        ShareLinkPasswords passwords, ShareLinkCache cache, TimeProvider time, ILogger<ShareLinkManager> logger)
    {
        _context = context;
        _access = access;
        _authManager = authManager;
        _passwords = passwords;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    /// <summary>The links of the dataset, newest first.</summary>
    public async Task<IReadOnlyList<ShareLinkDto>> List(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var dataset = (await ResolveAsync(orgSlug, dsSlug, ct)).Dataset;

        var links = await _context.DatasetShareLinks
            .AsNoTracking()
            .Where(l => l.DatasetId == dataset.Id)
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToListAsync(ct);

        return [.. links.Select(Describe)];
    }

    /// <summary>Creates a link of a private dataset.</summary>
    /// <exception cref="BadRequestException">A field is refused.</exception>
    /// <exception cref="ConflictException">The dataset is not private, its organization has no active owner, or it has
    /// all the links it can have.</exception>
    public async Task<ShareLinkDto> Create(string orgSlug, string dsSlug, ShareLinkCreateDto? request,
        CancellationToken ct = default)
    {
        var access = await ResolveAsync(orgSlug, dsSlug, ct);
        var dataset = access.Dataset;

        if (request == null)
            throw new BadRequestException("The link is the body of the request");

        var name = ShareLinkRules.Name(request.Name);
        var password = ShareLinkRules.Password(request.Password);
        var expiresAt = ShareLinkRules.ExpiresAt(request.ExpiresAt);
        var hideDownloads = ShareLinkRules.Required(request.HideDownloads, "hideDownloads");

        var now = _time.GetUtcNow();
        ShareLinkRules.EnsureFuture(expiresAt, stored: null, now);

        // Anyone reads a public or unlisted dataset by its address: the controls of a link would have no effect
        if ((access.Ddb.Meta.GetSafe().Visibility ?? Visibility.Private) != Visibility.Private)
            throw new ConflictException("A share link can be created only for a private dataset");

        // The link would open for nobody: the one who sends it learns it now, not from the client
        if (!await _authManager.IsOwnerActive(dataset.Organization.OwnerId))
            throw new ConflictException(
                "The organization of this dataset has no active owner, so a share link would not open");

        var link = new DatasetShareLink
        {
            Id = Guid.NewGuid(),
            DatasetId = dataset.Id,
            Token = CommonUtils.RandomString(DatasetShareLink.TokenLength),
            Name = name,
            PasswordHash = password == null ? null : _passwords.Hash(password),
            HideDownloads = hideDownloads,
            ExpiresAtUtc = expiresAt,
            CreatedAtUtc = now.UtcDateTime,
            CreatedBy = await _authManager.SafeGetCurrentUserName(),
            Version = 1
        };

        using (await Creations.AcquireAsync([dataset.Id.ToString(CultureInfo.InvariantCulture)], ct))
        {
            if (await _context.DatasetShareLinks.CountAsync(l => l.DatasetId == dataset.Id, ct) >=
                ShareLinkRules.MaxLinksPerDataset)
                throw new ConflictException(
                    $"A dataset can have {ShareLinkRules.MaxLinksPerDataset} share links; delete one to create another");

            _context.DatasetShareLinks.Add(link);
            await _context.SaveChangesAsync(CancellationToken.None);
        }

        _cache.Invalidate(link.Id);
        _logger.LogInformation("Share link {LinkId} of dataset {OrgSlug}/{DsSlug} created by {UserName}",
            link.Id, orgSlug, dsSlug, link.CreatedBy);

        return Describe(link);
    }

    /// <summary>Changes a link: its name, end date and download option, and its password when the request says so.</summary>
    /// <exception cref="BadRequestException">A field is missing or refused.</exception>
    /// <exception cref="NotFoundException">The dataset has no such link.</exception>
    /// <exception cref="ConflictException">The version of the request is not the stored one.</exception>
    public async Task<ShareLinkDto> Update(string orgSlug, string dsSlug, Guid id, ShareLinkUpdateDto? request,
        CancellationToken ct = default)
    {
        var dataset = (await ResolveAsync(orgSlug, dsSlug, ct)).Dataset;

        if (request == null)
            throw new BadRequestException("The link is the body of the request");

        if (!request.HasName)
            throw ShareLinkRules.Missing("name");
        if (!request.HasExpiresAt)
            throw ShareLinkRules.Missing("expiresAt");
        var hideDownloads = ShareLinkRules.Required(request.HideDownloads, "hideDownloads");
        var version = ShareLinkRules.Required(request.Version, "version");

        var name = ShareLinkRules.Name(request.Name);
        var expiresAt = ShareLinkRules.ExpiresAt(request.ExpiresAt);
        var password = ShareLinkRules.Password(request.Password);
        var removePassword = request.RemovePassword == true;
        if (password != null && removePassword)
            throw new InvalidFieldException("password", "Send a new password or removePassword, not both");

        var link = await _context.DatasetShareLinks
                       .AsTracking()
                       .FirstOrDefaultAsync(l => l.Id == id && l.DatasetId == dataset.Id, ct)
                   ?? throw new NotFoundException("The share link does not exist");

        if (link.Version != version)
            throw Changed();

        ShareLinkRules.EnsureFuture(expiresAt, link.ExpiresAtUtc, _time.GetUtcNow());

        // A change or removal of the password ends the sessions of the link; the other changes keep them
        if (password != null || (removePassword && link.PasswordHash != null))
        {
            link.PasswordHash = password == null ? null : _passwords.Hash(password);
            link.PasswordVersion++;
        }

        link.Name = name;
        link.ExpiresAtUtc = expiresAt;
        link.HideDownloads = hideDownloads;
        link.Version++;

        try
        {
            await _context.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw Changed(ex);
        }

        _cache.Invalidate(link.Id);
        _logger.LogInformation("Share link {LinkId} of dataset {OrgSlug}/{DsSlug} changed by {UserName}",
            link.Id, orgSlug, dsSlug, await _authManager.SafeGetCurrentUserName());

        return Describe(link);
    }

    /// <summary>Deletes a link; a link the dataset does not have is deleted already.</summary>
    public async Task Delete(string orgSlug, string dsSlug, Guid id, CancellationToken ct = default)
    {
        var dataset = (await ResolveAsync(orgSlug, dsSlug, ct)).Dataset;

        // One statement, whatever version the link has: a delete that lost a race finds nothing to delete
        var deleted = await _context.DatasetShareLinks
            .Where(l => l.Id == id && l.DatasetId == dataset.Id)
            .ExecuteDeleteAsync(CancellationToken.None);
        if (deleted == 0)
            return;

        _cache.Invalidate(id);
        _logger.LogInformation("Share link {LinkId} of dataset {OrgSlug}/{DsSlug} deleted by {UserName}",
            id, orgSlug, dsSlug, await _authManager.SafeGetCurrentUserName());
    }

    private Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, CancellationToken ct) =>
        _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetEdit, ct: ct);

    private static ConflictException Changed(Exception? inner = null) =>
        new("The share link was changed since it was loaded; load it again and repeat the change", inner);

    private ShareLinkDto Describe(DatasetShareLink link) => new()
    {
        Id = link.Id,
        Token = link.Token,
        Name = link.Name,
        HasPassword = link.PasswordHash != null,
        HideDownloads = link.HideDownloads,
        ExpiresAt = link.ExpiresAtUtc,
        State = ShareLinkState.Of(link.ExpiresAtUtc, _time.GetUtcNow()),
        CreatedAt = link.CreatedAtUtc,
        CreatedBy = link.CreatedBy,
        Version = link.Version
    };
}
