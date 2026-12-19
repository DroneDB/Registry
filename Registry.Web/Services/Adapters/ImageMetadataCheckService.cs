using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Server;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Models;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Background job behind <c>POST /sys/check-image-metadata</c>: reads the metadata of the photos of the datasets of a
/// scope again, in batches, and rescans the photos whose metadata libddb found damaged or unreadable
/// (<c>properties.warningCode</c> <c>xmp-damaged</c> or <c>metadata-unreadable</c>), so that the index gets what libddb
/// can recover from them. A photo indexed before libddb could recover metadata has no such code, so only this check
/// finds it.
/// <para>
/// One dataset at a time, 100 photos at a time (<see cref="BatchSize"/>): the check of a batch reads the head of each
/// file (no hash), the rescan of the affected photos of the batch reads them whole. The dataset is not locked: before it
/// is opened, and before every batch after the first, a dataset that is busy (an import or a rescan of the whole index
/// runs) is left incomplete and reported. The job queues no build: photos have none, and a photo whose type changed is
/// for the nightly completeness check. The caches of a dataset are invalidated once, after its last batch, when it
/// rescanned a photo, also when it was stopped or left incomplete.
/// </para>
/// <para>
/// A photo that fails (no answer for it, an error, a rescan that did not succeed) is reported and does not stop the
/// run, nor does a dataset that fails. A stop of the server stops the run before the next batch and Hangfire runs the
/// job again from the beginning: the batches that are done stay written, and the new run checks them again with the same result.
/// </para>
/// </summary>
/// <remarks>
/// One run at a time across the hosts: two would read the same files twice. A second run ends at once (Deleted).
/// </remarks>
[AutomaticRetry(Attempts = 0)]
[OneRunAtATime]
public class ImageMetadataCheckService
{
    /// <summary>The most photos of a dataset that one check, and one rescan, takes.</summary>
    public const int BatchSize = 100;

    private const string DamagedCode = "xmp-damaged";
    private const string UnreadableCode = "metadata-unreadable";
    private const string WarningCodeProperty = "warningCode";

    private static readonly EntryType[] PhotoTypes =
        [EntryType.Image, EntryType.GeoImage, EntryType.Panorama, EntryType.GeoPanorama];

    private readonly DatasetSweep _sweep;
    private readonly IDdbManager _ddbManager;
    private readonly IDatasetActivity _activity;
    private readonly IDatasetCacheInvalidator _caches;
    private readonly ILogger<ImageMetadataCheckService> _logger;

    public ImageMetadataCheckService(
        DatasetSweep sweep,
        IDdbManager ddbManager,
        IDatasetActivity activity,
        IDatasetCacheInvalidator caches,
        ILogger<ImageMetadataCheckService> logger)
    {
        _sweep = sweep ?? throw new ArgumentNullException(nameof(sweep));
        _ddbManager = ddbManager ?? throw new ArgumentNullException(nameof(ddbManager));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _caches = caches ?? throw new ArgumentNullException(nameof(caches));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <param name="orgSlug">Organization of the scope, or null for all organizations.</param>
    /// <param name="dsSlug">Dataset of the scope, or null for all datasets of the scope.</param>
    /// <param name="context">Hangfire context, injected at run time.</param>
    /// <param name="cancellationToken">Cancelled when the server shuts down: the run stops before the next batch.</param>
    public async Task CheckAsync(string? orgSlug, string? dsSlug, PerformContext? context,
        CancellationToken cancellationToken)
    {
        var console = JobConsole.For(_logger, context);
        var scope = DatasetScope.Parse(orgSlug, dsSlug);
        console.Info("Starting the check of the image metadata of {Scope}", scope);

        var totals = new Totals();
        var result = await _sweep.ForEachAsync(console, "Image metadata check",
            (dataset, ct) => CheckDatasetAsync(dataset, console, totals, ct), cancellationToken, scope);

        // A stop during the end of the last dataset does not leave the sweep by itself: a stopped run is never recorded
        // as completed, so that the job starts again
        cancellationToken.ThrowIfCancellationRequested();

        console.Info("Image metadata check completed: {Succeeded}/{Datasets} datasets, checked {Checked} photo(s), " +
                     "rescanned {Rescanned}, damaged {Damaged}, unreadable {Unreadable}, failed {Failed}, " +
                     "{Incomplete} dataset(s) not completed, {DatasetFailures} dataset failure(s)",
            result.Succeeded, result.Datasets, totals.Checked, totals.Rescanned, totals.Damaged, totals.Unreadable,
            totals.Failed, totals.Incomplete, result.Failed);
    }

    private async Task CheckDatasetAsync(SweptDataset dataset, JobConsole console, Totals totals, CancellationToken ct)
    {
        var report = new Report(dataset.Key);

        // Before the listing: the index of a dataset whose import has just started can have no photo yet
        if (await BusyReasonAsync(dataset, ct) is { } busyAtStart)
        {
            report.Stop(busyAtStart, null);
            totals.Add(report);
            report.WriteTo(console);
            return;
        }

        var photos = Open(dataset).FindSummaries(EntryQuery.OfTypes(null, PhotoTypes)).Select(e => e.Path).ToArray();
        if (photos.Length == 0)
            return;

        try
        {
            foreach (var batch in photos.Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                if (report.Checked > 0 && await BusyReasonAsync(dataset, ct) is { } busy)
                {
                    report.Stop(busy, photos.Length - report.Checked);
                    break;
                }

                // Opened for each batch: a dataset deleted in the meantime fails once, not once per photo
                CheckBatch(Open(dataset), batch, report, console, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            report.Stop("the run was stopped", photos.Length - report.Checked);
            throw;
        }
        finally
        {
            // A stop has to reach the caller, not a failure of what follows it (to the server log only: the job console
            // may be what failed)
            if (ct.IsCancellationRequested)
                await BestEffort.RunAsync(() => FinishAsync(dataset, report, console, totals), ex =>
                    _logger.LogWarning(ex, "Cannot finish the stopped image metadata check of {Dataset}", dataset.Key),
                    CancellationToken.None);
            else
                await FinishAsync(dataset, report, console, totals);
        }
    }

    /// <summary>
    /// What the batches that are done wrote stays, so the caches are renewed whatever stopped the dataset, and first:
    /// a report that cannot be written must not leave them stale.
    /// </summary>
    private async Task FinishAsync(SweptDataset dataset, Report report, JobConsole console, Totals totals)
    {
        try
        {
            if (report.RescanStarted)
                await _caches.InvalidateAllDatasetCachesAsync(dataset.OrgSlug, dataset.DsSlug);
        }
        finally
        {
            totals.Add(report);
            report.WriteTo(console);
        }
    }

    /// <summary>The index of the dataset; never created, so a dataset deleted during the run does not come back.</summary>
    private IDDB Open(SweptDataset dataset) => _ddbManager.Open(dataset.OrgSlug, dataset.InternalRef);

    /// <summary>Why the dataset cannot be checked now, or null when it is not busy.</summary>
    private async Task<string?> BusyReasonAsync(SweptDataset dataset, CancellationToken ct) =>
        await _activity.GetAsync(dataset.OrgSlug, dataset.DsSlug, ct) is { } busy
            ? $"the dataset is {busy.Kind} (task {busy.TaskId})"
            : null;

    private static void CheckBatch(IDDB ddb, string[] batch, Report report, JobConsole console, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var infos = Run(batch, ddb.GetFilesInfo, errors, console, ct);

        // Only now: a stop during the call leaves the photos of the batch unchecked
        report.Checked += batch.Length;

        var affected = new List<string>();
        foreach (var path in batch)
        {
            if (!infos.TryGetValue(path, out var entry))
            {
                report.Failed[path] = errors.GetValueOrDefault(path) ?? "libddb returned no metadata for it";
                continue;
            }

            switch (WarningCodeOf(entry))
            {
                case DamagedCode:
                    report.Damaged.Add(path);
                    affected.Add(path);
                    break;
                case UnreadableCode:
                    report.Unreadable.Add(path);
                    affected.Add(path);
                    break;
            }
        }

        if (affected.Count > 0)
            Rescan(ddb, affected, report, console, ct);
    }

    private static void Rescan(IDDB ddb, List<string> affected, Report report, JobConsole console, CancellationToken ct)
    {
        // Set before the call: it may write some photos and then fail
        report.RescanStarted = true;

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = Run(affected,
            paths => ddb.RescanIndex(new RescanOptions(Paths: paths, StopOnError: false))
                .DistinctBy(r => r.Path).ToDictionary(r => r.Path, StringComparer.Ordinal),
            errors, console, ct);

        foreach (var path in affected)
        {
            if (results.TryGetValue(path, out var rescanned) && rescanned.Success)
                report.Rescanned++;
            else
                report.Failed[path] = errors.GetValueOrDefault(path) ??
                                      (rescanned?.Error is { Length: > 0 } error
                                          ? $"the rescan failed: {error}"
                                          : "the rescan did not return it");
        }
    }

    /// <summary>
    /// One native call for <paramref name="paths"/>, answers by path. When the call throws, it is made again for each
    /// path on its own, so that the one that makes it throw is the only failure (its reason is in <paramref name="errors"/>).
    /// A stop cancels the run before anything of the call is counted: with a call that does not stop at an error,
    /// a stop returns fewer answers, not an error.
    /// </summary>
    private static IReadOnlyDictionary<string, T> Run<T>(IReadOnlyList<string> paths,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, T>> call, Dictionary<string, string> errors,
        JobConsole console, CancellationToken ct)
    {
        var answers = BestEffort.Get<IReadOnlyDictionary<string, T>?>(() =>
        {
            var all = call(paths);
            ct.ThrowIfCancellationRequested();
            return all;
        }, ex =>
        {
            console.Warning(ex, "A batch of {Count} photo(s) failed, trying them one by one: {Error}", paths.Count,
                ex.Message);
            return null;
        }, ct);
        if (answers != null)
            return answers;

        var single = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            BestEffort.Run(() =>
            {
                foreach (var (key, value) in call([path]))
                    single[key] = value;
                ct.ThrowIfCancellationRequested();
            }, ex => errors[path] = ex.Message, ct);
        }

        return single;
    }

    private static string? WarningCodeOf(Entry entry) =>
        entry.Properties is { } properties && properties.TryGetValue(WarningCodeProperty, out var code) &&
        code.ValueKind == JsonValueKind.String
            ? code.GetString()
            : null;

    /// <summary>What a run found in one dataset.</summary>
    private sealed class Report(string name)
    {
        public int Checked;
        public int Rescanned;
        public bool RescanStarted;
        public readonly List<string> Damaged = [];
        public readonly List<string> Unreadable = [];
        public readonly Dictionary<string, string> Failed = new(StringComparer.Ordinal);

        private string? _reason;
        private int? _notChecked;

        /// <summary>Whether the dataset was skipped or left before its last photo.</summary>
        public bool IsIncomplete => _reason != null;

        /// <summary>
        /// The dataset is left with <paramref name="notChecked"/> photos that were not checked (null: left before its
        /// photos were listed).
        /// </summary>
        public void Stop(string reason, int? notChecked)
        {
            _reason = reason;
            _notChecked = notChecked;
        }

        public void WriteTo(JobConsole console)
        {
            console.Info("{Dataset}: checked {Checked} photo(s), rescanned {Rescanned}, damaged {Damaged}, " +
                         "unreadable {Unreadable}, failed {Failed}",
                name, Checked, Rescanned, Damaged.Count, Unreadable.Count, Failed.Count);
            foreach (var path in Damaged)
                console.Info("{Dataset}: damaged XMP metadata: {Path}", name, path);
            foreach (var path in Unreadable)
                console.Info("{Dataset}: unreadable metadata: {Path}", name, path);
            foreach (var (path, reason) in Failed)
                console.Warning("{Dataset}: failed: {Path}: {Reason}", name, path, reason);
            if (_reason == null)
                return;
            if (_notChecked is { } notChecked)
                console.Warning("{Dataset} not completed: {Reason}; {NotChecked} photo(s) not checked", name, _reason,
                    notChecked);
            else
                console.Warning("{Dataset} not completed: {Reason}; no photo was checked", name, _reason);
        }
    }

    /// <summary>The counts of all the datasets of a run.</summary>
    private sealed class Totals
    {
        public int Checked;
        public int Rescanned;
        public int Damaged;
        public int Unreadable;
        public int Failed;
        public int Incomplete;

        public void Add(Report report)
        {
            Checked += report.Checked;
            Rescanned += report.Rescanned;
            Damaged += report.Damaged.Count;
            Unreadable += report.Unreadable.Count;
            Failed += report.Failed.Count;
            if (report.IsIncomplete)
                Incomplete++;
        }
    }
}
