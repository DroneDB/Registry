using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Server;
using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Models;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Background job behind <c>POST /sys/rescan-videos</c>: rescans the videos (MP4, MOV, M4V) of the datasets of a scope
/// that libddb has not read (no <c>properties.hasCover</c>: indexed before libddb read videos) or could not read
/// (<c>properties.warningCode</c> <c>video-not-read</c> or <c>video-telemetry-unreadable</c>), and queues the builds of
/// those with a position, which make their flight tracks. A second run reads only what is left.
/// <para>
/// One dataset at a time, <see cref="BatchSize"/> videos at a time, rescanned by their paths: each is committed on its
/// own and the dataset stays usable. A rescan by extension would read them all inside one write transaction. The
/// dataset is not locked: before it is opened, and before every batch after the first, a dataset that is busy (an
/// import or a rescan of the whole index runs) is left incomplete and reported.
/// </para>
/// <para>
/// A stop loses no build. The builds of a batch are queued right after its rescan, before the stop is checked, and when
/// the job starts on a dataset it queues the videos with a position that have no build (the server may have gone down
/// between a rescan and its queuing).
/// </para>
/// <para>
/// A video that fails is reported and does not stop the run, nor does a dataset that fails.
/// </para>
/// </summary>
/// <remarks>
/// One run at a time across the hosts: two would read the same files twice. A second run ends at once (Deleted).
/// </remarks>
[AutomaticRetry(Attempts = 0)]
[OneRunAtATime]
public class VideoRescanService
{
    /// <summary>The most videos of a dataset that one rescan takes. Each is read whole, so the batch is small.</summary>
    public const int BatchSize = 5;

    private const string NotReadCode = "video-not-read";
    private const string TelemetryUnreadableCode = "video-telemetry-unreadable";

    private static readonly EntryType[] VideoTypes = [EntryType.Video, EntryType.Geovideo];

    // The videos libddb reads; also what the rebuild is told was rescanned
    private static readonly RescanFilter ReadableVideos = RescanFilter.Parse("video,geovideo", "mp4,mov,m4v");

    private readonly DatasetSweep _sweep;
    private readonly IDdbManager _ddbManager;
    private readonly IDatasetActivity _activity;
    private readonly IDatasetCacheInvalidator _caches;
    private readonly BuildScheduler _builds;
    private readonly RescanRebuild _rebuild;
    private readonly ILogger<VideoRescanService> _logger;

    public VideoRescanService(
        DatasetSweep sweep,
        IDdbManager ddbManager,
        IDatasetActivity activity,
        IDatasetCacheInvalidator caches,
        BuildScheduler builds,
        RescanRebuild rebuild,
        ILogger<VideoRescanService> logger)
    {
        _sweep = sweep ?? throw new ArgumentNullException(nameof(sweep));
        _ddbManager = ddbManager ?? throw new ArgumentNullException(nameof(ddbManager));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _caches = caches ?? throw new ArgumentNullException(nameof(caches));
        _builds = builds ?? throw new ArgumentNullException(nameof(builds));
        _rebuild = rebuild ?? throw new ArgumentNullException(nameof(rebuild));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <param name="orgSlug">Organization of the scope, or null for all organizations.</param>
    /// <param name="dsSlug">Dataset of the scope, or null for all datasets of the scope.</param>
    /// <param name="context">Hangfire context, injected at run time.</param>
    /// <param name="cancellationToken">Cancelled when the server shuts down: the run stops before the next batch.</param>
    public async Task RescanAsync(string? orgSlug, string? dsSlug, PerformContext? context,
        CancellationToken cancellationToken)
    {
        var console = JobConsole.For(_logger, context);
        var scope = DatasetScope.Parse(orgSlug, dsSlug);
        console.Info("Starting the rescan of the videos of {Scope}", scope);

        var totals = new Totals();
        var result = await _sweep.ForEachAsync(console, "Video rescan",
            (dataset, ct) => RescanDatasetAsync(dataset, console, totals, ct), cancellationToken, scope);

        // A stopped run is never recorded as completed, so that the job starts again
        cancellationToken.ThrowIfCancellationRequested();

        console.Info("Video rescan completed: {Succeeded}/{Datasets} datasets, rescanned {Rescanned} video(s), " +
                     "failed {Failed}, not read {Unread}, queued {Queued} build(s), {NotQueued} not queued, " +
                     "{Incomplete} dataset(s) not completed, {DatasetFailures} dataset failure(s)",
            result.Succeeded, result.Datasets, totals.Rescanned, totals.Failed, totals.Unread, totals.Queued,
            totals.NotQueued, totals.Incomplete, result.Failed);
    }

    private async Task RescanDatasetAsync(SweptDataset dataset, JobConsole console, Totals totals,
        CancellationToken ct)
    {
        var report = new Report(dataset.Key);

        // Before the listing: the index of a dataset whose import has just started can have no video yet
        if (await _activity.BusyReasonAsync(dataset, ct) is { } busyAtStart)
        {
            report.Stop(busyAtStart, null);
            totals.Add(report);
            report.WriteTo(console);
            return;
        }

        var target = Open(dataset);
        var videos = target.Ddb.Find(EntryQuery.OfTypes(null, VideoTypes));
        var due = videos.Where(v => ReadableVideos.Matches(v) && IsDue(v)).Select(v => v.Path).ToArray();
        var rescanned = due.ToHashSet(StringComparer.Ordinal);
        var unchanged = videos.Where(v => v.Type == EntryType.Geovideo && !rescanned.Contains(v.Path))
            .Select(v => v.Path)
            .ToArray();

        try
        {
            // Those the rescan reads get their build after it, the others now
            report.Queued += (await _builds.QueueUnbuiltAsync(target, unchanged, BuildOrigin.Service, ct)).Count;

            if (due.Length > 0)
                console.Info("{Dataset}: {Count} video(s) to rescan", dataset.Key, due.Length);

            foreach (var batch in due.Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                if (report.Processed > 0 && await _activity.BusyReasonAsync(dataset, ct) is { } busy)
                {
                    report.Stop(busy, due.Length - report.Processed);
                    break;
                }

                // Opened for each batch: a dataset deleted in the meantime fails once, not once per video
                await RescanBatchAsync(Open(dataset), batch, report, console);
                console.Info("{Dataset}: {Done} of {Count} video(s) done", dataset.Key, report.Processed, due.Length);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report.Stop("the run was stopped", due.Length - report.Processed);
            throw;
        }
        finally
        {
            // A stop has to reach the caller, not a failure of what follows it (to the server log only: the job console
            // may be what failed)
            await DatasetRereads.FinishAsync(() => FinishAsync(dataset, report, console, totals), ex =>
                _logger.LogWarning(ex, "Cannot finish the stopped video rescan of {Dataset}", dataset.Key), ct);
        }
    }

    // It takes no stop token: a stop that arrives while the videos are read must not lose the builds of those written
    private async Task RescanBatchAsync(BuildTarget target, string[] batch, Report report, JobConsole console)
    {
        // Set before the call: it may write some videos and then fail
        report.CachesStale = true;

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = DatasetRereads.Answers(batch,
            paths => target.Ddb.RescanIndex(new RescanOptions(Paths: paths, StopOnError: false))
                .DistinctBy(r => r.Path).ToDictionary(r => r.Path, StringComparer.Ordinal),
            errors, console, CancellationToken.None);
        report.Processed += batch.Length;

        var written = new List<RescanResult>(batch.Length);
        foreach (var path in batch)
        {
            if (results.TryGetValue(path, out var result) && result.Success)
                written.Add(result);
            else
                report.Failed[path] = errors.GetValueOrDefault(path) ??
                                      (result?.Error is { Length: > 0 } error
                                          ? $"the rescan failed: {error}"
                                          : "the rescan did not return it");
        }

        if (written.Count == 0)
            return;

        report.Rescanned += written.Count;

        // The builds of the videos with a position, forced as after every rescan; it also renews the caches
        var rebuilt = await _rebuild.RunAsync(target, ReadableVideos, written, new ForcedBuilds(_builds, target),
            ct: CancellationToken.None);
        report.CachesStale = false;
        report.Queued += rebuilt.Queued;
        report.NotQueued += rebuilt.Failed;

        // libddb answers success for a video it cannot read: only the warning of its entry says so
        foreach (var result in written)
        {
            if (target.Ddb.GetEntry(result.Path) is { } entry &&
                DatasetRereads.WarningCodeOf(entry) is NotReadCode or TelemetryUnreadableCode)
                report.Unread[result.Path] = DatasetRereads.StringProperty(entry, "warning") ??
                                             DatasetRereads.WarningCodeOf(entry)!;
        }
    }

    private static bool IsDue(Entry video) =>
        video.Properties?.ContainsKey("hasCover") != true ||
        DatasetRereads.WarningCodeOf(video) is NotReadCode or TelemetryUnreadableCode;

    /// <summary>
    /// What the batches that are done wrote stays, so the caches are renewed whatever stopped the dataset, and first:
    /// a report that cannot be written must not leave them stale.
    /// </summary>
    private async Task FinishAsync(SweptDataset dataset, Report report, JobConsole console, Totals totals)
    {
        try
        {
            if (report.CachesStale)
                await _caches.InvalidateAllDatasetCachesAsync(dataset.OrgSlug, dataset.DsSlug);
        }
        finally
        {
            totals.Add(report);
            report.WriteTo(console);
        }
    }

    /// <summary>The index of the dataset; never created, so a dataset deleted during the run does not come back.</summary>
    private BuildTarget Open(SweptDataset dataset) =>
        new(_ddbManager.Open(dataset.OrgSlug, dataset.InternalRef),
            new DatasetKey(dataset.OrgSlug, dataset.InternalRef), dataset.OrgSlug, dataset.DsSlug);

    // Forced: a video read again can have another track under the same build key
    private sealed class ForcedBuilds(BuildScheduler builds, BuildTarget target) : IRescanBuildRunner
    {
        public Task BuildDataset() =>
            throw new NotSupportedException("The video rescan rebuilds videos, never the dataset");

        public Task BuildEntry(RescanResult entry) =>
            builds.QueueAsync(target, entry.Path, entry.Hash, force: true, BuildOrigin.Service);

        public Task BuildPending() => builds.RetryPendingAsync(target);
    }

    /// <summary>What a run found in one dataset.</summary>
    private sealed class Report(string name)
    {
        public int Processed;
        public int Rescanned;
        public int Queued;
        public int NotQueued;
        public bool CachesStale;
        public readonly Dictionary<string, string> Failed = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Unread = new(StringComparer.Ordinal);

        private string? _reason;
        private int? _left;

        /// <summary>Whether the dataset was skipped or left before its last video.</summary>
        public bool IsIncomplete => _reason != null;

        /// <summary>
        /// The dataset is left with <paramref name="left"/> videos that were not rescanned (null: left before its videos
        /// were listed).
        /// </summary>
        public void Stop(string reason, int? left)
        {
            _reason = reason;
            _left = left;
        }

        public void WriteTo(JobConsole console)
        {
            // A dataset with nothing to do has no line
            if (_reason == null && Processed == 0 && Queued == 0)
                return;

            console.Info("{Dataset}: rescanned {Rescanned} video(s), failed {Failed}, not read {Unread}, " +
                         "queued {Queued} build(s), {NotQueued} not queued",
                name, Rescanned, Failed.Count, Unread.Count, Queued, NotQueued);
            foreach (var (path, reason) in Failed)
                console.Warning("{Dataset}: failed: {Path}: {Reason}", name, path, reason);
            foreach (var (path, warning) in Unread)
                console.Warning("{Dataset}: not read: {Path}: {Warning}", name, path, warning);
            if (_reason == null)
                return;
            if (_left is { } left)
                console.Warning("{Dataset} not completed: {Reason}; {Left} video(s) not rescanned", name, _reason, left);
            else
                console.Warning("{Dataset} not completed: {Reason}; no video was rescanned", name, _reason);
        }
    }

    /// <summary>The counts of all the datasets of a run.</summary>
    private sealed class Totals
    {
        public int Rescanned;
        public int Failed;
        public int Unread;
        public int Queued;
        public int NotQueued;
        public int Incomplete;

        public void Add(Report report)
        {
            Rescanned += report.Rescanned;
            Failed += report.Failed.Count;
            Unread += report.Unread.Count;
            Queued += report.Queued;
            NotQueued += report.NotQueued;
            if (report.IsIncomplete)
                Incomplete++;
        }
    }
}
