using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using static Registry.Web.Services.CacheCategories;

namespace Registry.Web.Services.Objects;

/// <summary>
/// What an entry command changes beyond its entries, at once (uploads coalesce their caches,
/// <see cref="IDatasetChangeCoalescer"/>): the dataset thumbnail when a thumbnail candidate changed, the dataset's OGC
/// documents, for entries that arrive, their builds and the pending builds that waited for them, and, for entries that
/// leave, the builds queued for them and the waits for files of their builds
/// (<see cref="IBuildNotificationRecorder.EntriesLeftAsync"/>). A build is queued for the path of its entry, so an
/// entry that moves takes no build along: the move withdraws the builds of the path it leaves and queues one at the
/// path it comes to. Either way the other files of the folders it leaves and reaches are checked: the build of a main
/// file that libddb dropped because a companion file of its folder went or came is queued again. The entries have
/// changed already when it is told: a notification that fails is logged, never the failure of the command that changed
/// them (a client told that a completed move failed would retry it against a source that is gone).
/// </summary>
public sealed class EntryChangeNotifier
{
    private readonly ICacheManager _cache;
    private readonly IOgcLayerCatalog _ogcCatalog;
    private readonly BuildScheduler _builds;
    private readonly EntryJobs _jobs;
    private readonly IBuildNotificationRecorder _notifications;
    private readonly string[] _thumbnailCandidates;
    private readonly ILogger<EntryChangeNotifier> _logger;

    public EntryChangeNotifier(ICacheManager cache, IOgcLayerCatalog ogcCatalog, BuildScheduler builds, EntryJobs jobs,
        IBuildNotificationRecorder notifications, IOptions<ThumbnailOptions> thumbnails,
        ILogger<EntryChangeNotifier> logger)
    {
        _cache = cache;
        _ogcCatalog = ogcCatalog;
        _builds = builds;
        _jobs = jobs;
        _notifications = notifications;
        _thumbnailCandidates = thumbnails.Value.Candidates;
        _logger = logger;
    }

    /// <summary>
    /// Entries at <paramref name="paths"/> arrived in the dataset (moved, copied or transferred into it): the caches of
    /// <see cref="EntriesChangedAsync"/>, a build of each of their files that is buildable and not built
    /// (<see cref="BuildScheduler.QueueUnbuiltAsync"/>: a build that was queued for the path a file had before is no
    /// build of the path it has now), the check of the other files of their folders
    /// (<see cref="BuildScheduler.QueueUnbuiltBesideAsync"/>), then the retry of the pending builds that waited for a
    /// file of that name (<see cref="BuildScheduler.RetryPendingAsync"/>, which libddb made due; it never throws).
    /// </summary>
    /// <returns>The builds queued (none when they could not be queued: logged).</returns>
    public Task<IReadOnlyList<QueuedBuild>> EntriesArrivedAsync(DatasetAccess access, string orgSlug,
        string dsSlug, IReadOnlyCollection<string> paths) =>
        EntriesMovedAsync(access, orgSlug, dsSlug, [], paths);

    /// <summary>
    /// Entries at <paramref name="paths"/> left the dataset of <paramref name="access"/> (deleted, or moved to another
    /// path or dataset): the builds queued for them that no worker has started are withdrawn
    /// (<see cref="EntryJobs.WithdrawBuildsAsync"/>), then
    /// <see cref="EntriesLeftAsync(string, string, IReadOnlyCollection{string})"/>, then the check of the files that stay
    /// in their folders (<see cref="BuildScheduler.QueueUnbuiltBesideAsync"/>).
    /// </summary>
    public Task EntriesLeftAsync(DatasetAccess access, string orgSlug, string dsSlug,
        IReadOnlyCollection<string> paths) =>
        EntriesMovedAsync(access, orgSlug, dsSlug, paths, []);

    /// <summary>
    /// Entries left <paramref name="left"/> and arrived at <paramref name="arrived"/> in the dataset of
    /// <paramref name="access"/> (a move, or one side of it): what <see cref="EntriesLeftAsync(DatasetAccess, string,
    /// string, IReadOnlyCollection{string})"/> does for the paths left and <see cref="EntriesArrivedAsync"/> for the
    /// paths reached, with one check of the files of the folders of both: libddb reads a main file again when a
    /// companion file of its folder goes or comes and drops the build made with it, and neither the remove nor the move
    /// says which entries it changed, so each folder the operation touched is listed once (never the dataset) and each
    /// file there that is buildable and not built gets one build. The entries have changed already: a failure is
    /// logged, never thrown.
    /// </summary>
    /// <returns>The builds queued (none when they could not be queued: logged).</returns>
    public async Task<IReadOnlyList<QueuedBuild>> EntriesMovedAsync(DatasetAccess access, string orgSlug,
        string dsSlug, IReadOnlyCollection<string> left, IReadOnlyCollection<string> arrived)
    {
        if (left.Count > 0)
        {
            await BestEffort.RunAsync(() => _jobs.WithdrawBuildsAsync(access, orgSlug, dsSlug, left),
                ex => _logger.LogWarning(ex, "Cannot withdraw the builds of {Count} entries that left {OrgSlug}/{DsSlug}",
                    left.Count, orgSlug, dsSlug));
            await EntriesLeftAsync(orgSlug, dsSlug, left);
        }

        var target = BuildTarget.Of(access, orgSlug, dsSlug);
        var queued = new List<QueuedBuild>();
        if (arrived.Count > 0)
        {
            await EntriesChangedAsync(orgSlug, dsSlug, arrived);
            queued.AddRange(await BestEffort.GetAsync(
                () => _builds.QueueUnbuiltAsync(target, [.. arrived.SelectMany(p => FilesAt(access.Ddb, p))]),
                ex =>
                {
                    _logger.LogWarning(ex, "Cannot queue the builds of {Count} entries that arrived in {OrgSlug}/{DsSlug}",
                        arrived.Count, orgSlug, dsSlug);
                    return [];
                }));
        }

        // After the builds of the files that arrived, which a file of their folder then has
        queued.AddRange(await BestEffort.GetAsync(
            () => _builds.QueueUnbuiltBesideAsync(target, [.. left, .. arrived]),
            ex =>
            {
                _logger.LogWarning(ex, "Cannot check the builds of the folders of {Count} entries in {OrgSlug}/{DsSlug}",
                    left.Count + arrived.Count, orgSlug, dsSlug);
                return [];
            }));

        if (arrived.Count > 0)
            await _builds.RetryPendingAsync(target);
        return queued;
    }

    /// <summary>
    /// Entries at <paramref name="paths"/> left the dataset (deleted, or moved to another path or dataset): the caches of
    /// <see cref="EntriesChangedAsync"/>, then the end of the waits for files of their builds and of the builds of the
    /// entries under them, so the same file put back is told again when it waits. The entries are gone already: a
    /// database that cannot end the waits is logged, never the failure of the command that removed them.
    /// </summary>
    public async Task EntriesLeftAsync(string orgSlug, string dsSlug, IReadOnlyCollection<string> paths)
    {
        await EntriesChangedAsync(orgSlug, dsSlug, paths);
        await BestEffort.RunAsync(() => _notifications.EntriesLeftAsync(orgSlug, dsSlug, paths, CancellationToken.None),
            ex => _logger.LogWarning(ex, "Cannot end the waits for files of {Count} entries that left {OrgSlug}/{DsSlug}",
                paths.Count, orgSlug, dsSlug));
    }

    /// <summary>Entries at <paramref name="paths"/> were added, changed or removed.</summary>
    public async Task EntriesChangedAsync(string orgSlug, string dsSlug, IEnumerable<string> paths)
    {
        if (paths.Any(p => DatasetThumbnails.IsCandidateFile(p, _thumbnailCandidates)))
            await BestEffort.RunAsync(() => InvalidateDatasetThumbnailAsync(orgSlug, dsSlug), ex => _logger.LogWarning(
                ex, "Cannot invalidate the dataset thumbnail of {OrgSlug}/{DsSlug}", orgSlug, dsSlug));

        await _ogcCatalog.InvalidateAsync(orgSlug, dsSlug);
    }

    // The files of the entry at `path` the index lists (none when it is gone)
    private static string[] FilesAt(IDDB ddb, string path) =>
        ddb.GetEntry(path) is { } entry ? ddb.IndexedFilesOf(entry) : [];

    private async Task InvalidateDatasetThumbnailAsync(string orgSlug, string dsSlug)
    {
        _logger.LogDebug("Invalidating dataset thumbnail cache for {OrgSlug}/{DsSlug}", orgSlug, dsSlug);
        await _cache.RemoveByCategoryAsync(MagicStrings.ThumbnailCacheSeed, ForDatasetThumbnail(orgSlug, dsSlug));
    }
}
