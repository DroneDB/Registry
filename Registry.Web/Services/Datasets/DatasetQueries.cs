using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Datasets;

/// <summary>
/// What the dataset list shows of each dataset besides its row: its summary (sizes and properties, cached until its index
/// changes) and whether a task imports it or rescans its index now (<see cref="IDatasetActivity"/>, read live).
/// </summary>
public sealed record DatasetListState(IDatasetSummaryProvider Summaries, IDatasetActivity Activity);

/// <summary>What the root entry of a dataset says besides its index.</summary>
/// <param name="Urls">Its address.</param>
/// <param name="Brands">The brand of its owner.</param>
public sealed record RootEntrySources(IUrlBuilder Urls, BrandReader Brands);

/// <summary>The datasets as their readers see them: the datasets of an organization listed to them, one dataset, its root entry, its stamp.</summary>
public sealed class DatasetQueries
{
    private const string SharedLinkProperty = "sharedLink";
    private const string BrandProperty = "brand";

    private readonly IDatasetAccessResolver _access;
    private readonly IAuthManager _authManager;
    private readonly RegistryContext _context;
    private readonly DatasetListState _state;
    private readonly IDdbManager _ddbManager;
    private readonly IUrlBuilder _urls;
    private readonly ThumbnailOptions _thumbnails;
    private readonly BrandReader _brands;

    public DatasetQueries(IDatasetAccessResolver access, IAuthManager authManager, RegistryContext context, DatasetListState state, IDdbManager ddbManager, RootEntrySources rootEntry, IOptions<ThumbnailOptions> thumbnails)
    {
        _access = access;
        _authManager = authManager;
        _context = context;
        _state = state;
        _ddbManager = ddbManager;
        _urls = rootEntry.Urls;
        _thumbnails = thumbnails.Value;
        _brands = rootEntry.Brands;
    }

    public async Task<IEnumerable<DatasetDto>> List(string orgSlug, bool includeThumbnailCheck = false, CancellationToken ct = default) =>
        (await ListPage(orgSlug, new DatasetListQuery(), includeThumbnailCheck, ct: ct)).Items;

    /// <summary>A dataset listed to the current user, with what they may do with it.</summary>
    public sealed record ListedDataset(Dataset Dataset, DatasetPermissionsDto Permissions);

    /// <summary>
    /// The datasets of <paramref name="orgSlug"/> listed to the current user
    /// (<see cref="IAuthManager.CanListDataset(Dataset)"/>: those they can read, without the unlisted ones of an
    /// organization they are not part of): the one rule of every listing of an organization's datasets. No native index
    /// is opened (the visibility comes from its cache).
    /// </summary>
    public async Task<IReadOnlyList<ListedDataset>> ListedDatasetsAsync(string orgSlug, CancellationToken ct = default)
    {
        var org = await _access.ResolveOrganizationAsync(orgSlug, AccessType.Read, withDatasets: true, ct: ct);

        var datasets = org.Datasets.ToArray();

        // Owner/admin: every dataset is listed, with full permissions
        var isOwnerOrAdmin = await _authManager.IsOwnerOrAdmin(org);

        // The members are read once for every dataset, not loaded by each check
        if (!isOwnerOrAdmin && org.Users == null)
            await _context.Entry(org).Collection(o => o.Users).LoadAsync(ct);

        var listed = new List<ListedDataset>();

        foreach (var ds in datasets)
        {
            DatasetPermissionsDto permissions;

            if (isOwnerOrAdmin)
            {
                // Owner/admin has full access - skip permission check
                permissions = new DatasetPermissionsDto
                {
                    CanRead = true,
                    CanWrite = true,
                    CanDelete = true
                };
            }
            else
            {
                if (!await _authManager.CanListDataset(ds))
                    continue;

                permissions = await _authManager.GetDatasetPermissions(ds);
            }

            listed.Add(new ListedDataset(ds, permissions));
        }

        return listed;
    }

    public async Task<(IReadOnlyList<DatasetDto> Items, int Total)> ListPage(string orgSlug, DatasetListQuery query,
        bool includeThumbnailCheck = false, CancellationToken ct = default)
    {
        var datasets = await ListedDatasetsAsync(orgSlug, ct);

        var listed = new List<(DatasetDto Dto, Dataset Dataset)>();

        foreach (var (ds, permissions) in datasets)
        {
            // Sizes and properties are cached per dataset until its index changes
            var summary = _state.Summaries.Get(orgSlug, ds.InternalRef);

            listed.Add((new DatasetDto
            {
                Slug = ds.Slug,
                CreationDate = ds.CreationDate,
                Properties = summary.Properties,
                Size = summary.Size,
                LastModified = summary.LastModified,
                Permissions = permissions
            }, ds));
        }

        var bySlug = listed.ToDictionary(r => r.Dto.Slug, r => r.Dataset);
        var matching = query.Apply(listed.Select(r => r.Dto)).ToList();
        // The total counts with every filter of the page, only without the paging (FR-DEV-14)
        var total = (query with { Skip = 0, Take = null }).Apply(listed.Select(r => r.Dto)).Count();

        // The datasets of the page that a task imports or rescans, in one query: the list shows them as busy
        var busy = await _state.Activity.GetForOrgAsync(orgSlug, [.. matching.Select(d => d.Slug)], ct);
        foreach (var dto in matching)
            dto.Busy = busy.TryGetValue(dto.Slug, out var state)
                ? new DatasetBusyDto { Kind = state.Kind, TaskId = state.TaskId, Progress = state.ProgressPercent }
                : null;

        // The only per-dataset native call left: for the page shown, not the whole organization, and not on a busy
        // dataset (its index is being rewritten)
        if (includeThumbnailCheck)
            foreach (var dto in matching.Where(d => d.Busy == null))
                dto.HasThumbnail = CheckHasThumbnail(_ddbManager.Get(orgSlug, bySlug[dto.Slug].InternalRef));

        return (matching, total);
    }

    public async Task<DatasetDto> GetDataset(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);
        var dataset = access.Dataset;

        var ddb = access.Ddb;

        var dto = dataset.ToDto(ddb.GetInfo());
        dto.LastModified = ddb.GetIndexFileState()?.LastWriteUtc;
        dto.Permissions = await _authManager.GetDatasetPermissions(dataset);
        dto.HasThumbnail = CheckHasThumbnail(ddb);

        return dto;
    }

    // The rule of the thumbnail endpoint (ObjectRenderService: the first candidate the dataset has), so that
    // hasThumbnail is true exactly when the thumbnail is served: one lookup per candidate, no listing of the root
    private bool CheckHasThumbnail(IDDB ddb) => _thumbnails.Candidates.Any(ddb.EntryExists);

    public async Task<EntryDto[]> GetEntry(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);
        var dataset = access.Dataset;

        var ddb = access.Ddb;

        var info = ddb.GetInfo();
        info.Depth = 0;
        info.Path = _urls.GenerateDatasetUrl(dataset, true);

        var dto = info.ToDto();
        dto.Properties = DatasetMeta.WithoutHiddenKeys(dto.Properties);

        // Add permissions to properties
        if (dto.Properties == null)
            dto.Properties = new Dictionary<string, JsonElement>();

        var permissions = await _authManager.GetDatasetPermissions(dataset);
        dto.Properties["permissions"] = JsonSerializer.SerializeToElement(permissions, ApiJson.Options);

        // Whether the dataset has a cover: its thumbnail is requested only then, so a dataset without one
        // logs no 404 in the browser console (FR-XC-10, FR-EXP-28)
        dto.Properties["hasThumbnail"] = JsonSerializer.SerializeToElement(CheckHasThumbnail(ddb), ApiJson.Options);

        // Tells the Hub that the caller reads the dataset only through a share link. Only the server says so: a
        // property of that name stored in the dataset is not it
        dto.Properties.Remove(SharedLinkProperty);
        if (await _authManager.GetSharedLinkAccess(dataset) is { } link)
            dto.Properties[SharedLinkProperty] = JsonSerializer.SerializeToElement(
                new SharedLinkDto { HideDownloads = link.HideDownloads, ExpiresAt = link.ExpiresAtUtc }, ApiJson.Options);

        // The brand of the owner, for every caller who may read the dataset; as above, only the server says it
        dto.Properties.Remove(BrandProperty);
        if (await _brands.OfAsync(dataset.Organization.OwnerId, ct) is { } brand)
            dto.Properties[BrandProperty] = JsonSerializer.SerializeToElement(brand, ApiJson.Options);

        return [dto];
    }

    public async Task<StampDto> GetStamp(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);

        // The id is the dataset's, not the stamp's: the stamp comes from libddb, which does not know InternalRef
        var stamp = access.Ddb.GetStamp().ToDto();
        stamp.DatasetId = DatasetId.Of(access.Dataset.InternalRef);
        return stamp;
    }
}
