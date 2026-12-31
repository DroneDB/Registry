using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Models;

namespace Registry.Web.Services.Stac;

/// <summary>
/// The datasets a caller may list in STAC, their names, and the cache of the per-caller listings.
/// A listing costs one database query (untracked, with the organizations and their members, so the access check
/// of a member loads nothing) and no cache round trip per dataset once warm: the visibility and the name of a
/// dataset come from caches kept in process memory. The listings are keyed by the STAC generation, which
/// <see cref="IDatasetListingInvalidator"/> renews whenever a dataset changes in a way that can change them.
/// </summary>
public sealed class StacCatalog
{
    // A listing is made from the plans and the members as stored (ListedDatasetsAsync), and kept only as long as the
    // access information of a user may be old: a change made on another host, whose invalidation does not reach this
    // one when the hosts share no cache, is seen within that time
    private static readonly RecordCacheOptions ListingCache =
        RecordCacheOptions.For(UserAuthSnapshotCache.DefaultExpiration);

    private readonly RegistryContext _context;
    private readonly IAuthManager _authManager;
    private readonly ICacheManager _cacheManager;
    private readonly IDdbManager _ddbManager;
    private readonly IRecordCache _records;
    private readonly CacheGenerations _generations;
    private readonly IUrlBuilder _urls;

    public StacCatalog(RegistryContext context, IAuthManager authManager, ICacheManager cacheManager,
        IDdbManager ddbManager, IRecordCache records, CacheGenerations generations, IUrlBuilder urls)
    {
        _urls = urls;
        _context = context;
        _authManager = authManager;
        _cacheManager = cacheManager;
        _ddbManager = ddbManager;
        _records = records;
        _generations = generations;
    }

    /// <summary>
    /// The datasets listed to the current caller (<see cref="IAuthManager.CanListDataset(Dataset)"/>: those they can
    /// read, without the unlisted ones of an organization they are not part of), ordered by id so that collection
    /// offsets and search tokens stay stable across requests. No native index is opened (the visibility comes from its
    /// cache).
    /// </summary>
    public Task<List<Dataset>> ListedDatasetsAsync(CancellationToken ct = default) =>
        DatasetsWhereAsync(_authManager.CanListDataset, ct);

    /// <summary>
    /// <see cref="ListedDatasetsAsync(CancellationToken)"/> for the user <paramref name="userId"/> (null: anonymous),
    /// for a listing that is kept (<see cref="ListingAsync"/>): the accounts that decide it are read from the store.
    /// </summary>
    public Task<List<Dataset>> ListedDatasetsAsync(string? userId, CancellationToken ct = default) =>
        DatasetsWhereAsync(ds => _authManager.CanListDataset(ds, userId), ct,
            datasets => _authManager.ReadAccountsNowAsync(datasets.Select(ds => ds.Organization.OwnerId).Append(userId)
                .OfType<string>().Distinct().ToList()));

    /// <summary>
    /// The datasets the current caller can read, in the order of
    /// <see cref="ListedDatasetsAsync(CancellationToken)"/>: the unlisted ones too, for a request that names its
    /// collections (a caller with the link of an unlisted dataset knows its id).
    /// </summary>
    public Task<List<Dataset>> ReadableDatasetsAsync(CancellationToken ct = default) =>
        DatasetsWhereAsync(ds => _authManager.RequestAccess(ds, PermissionMatrix.DatasetRead), ct);

    private async Task<List<Dataset>> DatasetsWhereAsync(Func<Dataset, Task<bool>> shown, CancellationToken ct,
        Func<IReadOnlyList<Dataset>, Task>? prepare = null)
    {
        var datasets = await _context.Datasets
            .AsNoTrackingWithIdentityResolution()
            .Include(ds => ds.Organization).ThenInclude(org => org.Users)
            .OrderBy(ds => ds.Id)
            .ToListAsync(ct);

        if (prepare != null)
            await prepare(datasets);

        var result = new List<Dataset>(datasets.Count);
        foreach (var ds in datasets)
        {
            if (await shown(ds))
                result.Add(ds);
        }

        return result;
    }

    /// <summary>The display name of a dataset, or null when it has none.</summary>
    public Task<string?> NameAsync(Dataset ds, CancellationToken ct = default) =>
        _cacheManager.GetDatasetNameAsync(ds.Organization.Slug, ds.InternalRef, _ddbManager, ct);

    /// <summary>
    /// A listing of the current caller, cached in the current STAC generation under the key
    /// <paramref name="keyOf"/> makes of the generation and of who asks and at which address
    /// (<see cref="CacheCategories.StacCaller"/>): the user id, never the name, and the host the links of the listing point
    /// to. <paramref name="create"/> computes it once for the concurrent callers of the key, on the
    /// <typeparamref name="TService"/> of the record cache's own scope (the request that started it may end first),
    /// with the caller taken before as values; it gets the shared computation's token (canceled once no caller waits).
    /// </summary>
    public async Task<T> ListingAsync<TService, T>(Func<string, string, string> keyOf,
        Func<TService, StacListingCaller, CancellationToken, Task<T>> create, CancellationToken ct = default)
        where TService : notnull
    {
        var generation = await _generations.CurrentAsync(CacheCategories.StacGeneration, ct);
        var caller = new StacListingCaller(await _authManager.GetCurrentUserId(), _urls.GetLocalHost());
        var key = keyOf(generation, CacheCategories.StacCaller(caller.UserId, caller.Host));
        return await _records.GetOrCreateRecordAsync<TService, T>(key,
            (service, token) => create(service, caller, token), ListingCache, ct);
    }
}

/// <summary>
/// Who a STAC listing is for: the id of the user (null: an anonymous caller) and the host its links point to
/// (<see cref="IUrlBuilder.GetLocalHost"/>).
/// </summary>
public sealed record StacListingCaller(string? UserId, string Host)
{
    /// <summary>The URLs of the listing.</summary>
    public StacUrls Urls => StacUrls.At(Host);
}
