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
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.PlatformTasks;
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
/// path it comes to. The entries have changed already when it is told: a notification that fails is logged, never
/// the failure of the command that changed them (a client told that a completed move failed would retry it against a
/// source that is gone).
/// </summary>
public sealed class EntryChangeNotifier
{
    private readonly ICacheManager _cache;
    private readonly IOgcLayerCatalog _ogcCatalog;
    private readonly BuildScheduler _builds;
    private readonly IJobIndexQuery _jobIndex;
    private readonly IBackgroundJobsProcessor _jobs;
    private readonly IBuildNotificationRecorder _notifications;
    private readonly string[] _thumbnailCandidates;
    private readonly ILogger<EntryChangeNotifier> _logger;

    public EntryChangeNotifier(ICacheManager cache, IOgcLayerCatalog ogcCatalog, BuildScheduler builds,
        IJobIndexQuery jobIndex, IBackgroundJobsProcessor jobs, IBuildNotificationRecorder notifications,
        IOptions<ThumbnailOptions> thumbnails, ILogger<EntryChangeNotifier> logger)
    {
        _cache = cache;
        _ogcCatalog = ogcCatalog;
        _builds = builds;
        _jobIndex = jobIndex;
        _jobs = jobs;
        _notifications = notifications;
        _thumbnailCandidates = thumbnails.Value.Candidates;
        _logger = logger;
    }

    /// <summary>
    /// Entries at <paramref name="paths"/> arrived in the dataset (moved, copied or transferred into it): the caches of
    /// <see cref="EntriesChangedAsync"/>, a build of each of their files that is buildable and not built
    /// (<see cref="BuildScheduler.QueueUnbuiltAsync"/>: a build that was queued for the path a file had before is no
    /// build of the path it has now), then the retry of the pending builds that waited for a file of that name
    /// (<see cref="BuildScheduler.RetryPendingAsync"/>, which libddb made due; it never throws).
    /// </summary>
    /// <returns>The builds queued for the files that arrived (none when they could not be queued: logged).</returns>
    public async Task<IReadOnlyList<QueuedBuild>> EntriesArrivedAsync(DatasetAccess access, string orgSlug,
        string dsSlug, IReadOnlyCollection<string> paths)
    {
        await EntriesChangedAsync(orgSlug, dsSlug, paths);

        var target = BuildTarget.Of(access, orgSlug, dsSlug);
        var queued = await BestEffort.GetAsync(
            () => _builds.QueueUnbuiltAsync(target, [.. paths.SelectMany(p => FilesAt(access.Ddb, p))]),
            ex =>
            {
                _logger.LogWarning(ex, "Cannot queue the builds of {Count} entries that arrived in {OrgSlug}/{DsSlug}",
                    paths.Count, orgSlug, dsSlug);
                return [];
            });

        await _builds.RetryPendingAsync(target);
        return queued;
    }

    /// <summary>
    /// Entries at <paramref name="paths"/> left the dataset of <paramref name="access"/> (deleted, or moved to another
    /// path or dataset): the builds queued for them, and for the files under them, that no worker has started are
    /// withdrawn (they would fail on a path the index no longer has; a build of a file that is still at its path, one
    /// that arrived in a moved folder after its copy was made, stays), then <see cref="EntriesLeftAsync(string, string, IReadOnlyCollection{string})"/>.
    /// A build that has started ends without building when it finds its entry gone.
    /// </summary>
    public async Task EntriesLeftAsync(DatasetAccess access, string orgSlug, string dsSlug,
        IReadOnlyCollection<string> paths)
    {
        await BestEffort.RunAsync(() => WithdrawBuildsAsync(access.Ddb, orgSlug, dsSlug, paths),
            ex => _logger.LogWarning(ex, "Cannot withdraw the builds of {Count} entries that left {OrgSlug}/{DsSlug}",
                paths.Count, orgSlug, dsSlug));
        await EntriesLeftAsync(orgSlug, dsSlug, paths);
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

    private async Task WithdrawBuildsAsync(IDDB ddb, string orgSlug, string dsSlug, IReadOnlyCollection<string> paths)
    {
        var jobs = await _jobIndex.GetActiveUnderAsync(orgSlug, dsSlug, HeavyToolIds.Build, paths);
        foreach (var job in jobs.Where(j => j.Path != null && !ddb.EntryExists(j.Path)))
        {
            if (TaskCanceller.DeleteIfNotStarted(_jobs, job.JobId, _logger))
                _logger.LogInformation("Withdrew build {JobId} of '{Path}' in {OrgSlug}/{DsSlug}: the entry left the path",
                    job.JobId, job.Path, orgSlug, dsSlug);
        }
    }

    private async Task InvalidateDatasetThumbnailAsync(string orgSlug, string dsSlug)
    {
        _logger.LogDebug("Invalidating dataset thumbnail cache for {OrgSlug}/{DsSlug}", orgSlug, dsSlug);
        await _cache.RemoveByCategoryAsync(MagicStrings.ThumbnailCacheSeed, ForDatasetThumbnail(orgSlug, dsSlug));
    }
}
