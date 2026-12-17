using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Registry.Ports.DroneDB;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Builds;

/// <summary>
/// The one place that queues builds of a dataset: whether an entry is buildable and whether a dataset has
/// deferred builds comes from libddb (the build manifest); the scheduler only queues. Before the first
/// job of a call is queued, the dataset is flagged as having pending builds, so a build that fails at once is
/// retried by the pending-build coordinator (the flag must precede the job, or a quick failure is missed).
/// Entries that arrive in a dataset (<see cref="QueueAddedAsync"/>) also start the retry of the pending builds
/// that waited for them (<see cref="RetryPendingAsync"/>).
/// </summary>
public sealed class BuildScheduler : IUnbuiltBuildQueue
{
    private readonly IBuildArtifactResolver _artifacts;
    private readonly IBackgroundJobsProcessor _jobs;
    private readonly IPendingBuildFlag _pending;
    private readonly IPendingBuildRetry _retries;
    private readonly IBuildRequester _requester;
    private readonly IJobIndexQuery _jobIndex;
    private readonly ILogger<BuildScheduler> _logger;

    public BuildScheduler(IBuildArtifactResolver artifacts, IBackgroundJobsProcessor jobs, IPendingBuildFlag pending,
        IPendingBuildRetry retries, IBuildRequester requester, IJobIndexQuery jobIndex, ILogger<BuildScheduler> logger)
    {
        _artifacts = artifacts;
        _jobs = jobs;
        _pending = pending;
        _retries = retries;
        _requester = requester;
        _jobIndex = jobIndex;
        _logger = logger;
    }

    /// <summary>
    /// What the arrival of <paramref name="paths"/> in the dataset calls for: a build of each buildable one
    /// (<see cref="QueueBuildableAsync"/>), then the retry of the pending builds that waited for one of them
    /// (<see cref="RetryPendingAsync"/>), as the one call of every path that adds entries.
    /// </summary>
    /// <returns>The builds queued (the buildable paths).</returns>
    public async Task<IReadOnlyList<QueuedBuild>> QueueAddedAsync(BuildTarget target, IReadOnlyList<string> paths,
        BuildOrigin? origin = null, CancellationToken ct = default)
    {
        var queued = await QueueBuildableAsync(target, paths, origin, ct);
        await RetryPendingAsync(target);
        return queued;
    }

    /// <summary>
    /// Starts the pending-build coordinator when libddb reports pending work a retry can progress and none is live:
    /// libddb makes a build that waited for missing files due when one of them is added or moved into the dataset,
    /// and a non-buildable file (an .mtl, a .dbf) queues no build whose end would start the retry. One native call
    /// when nothing is retryable; never throws.
    /// </summary>
    /// <returns>The coordinator's job id, or null when none was started.</returns>
    public Task<string?> RetryPendingAsync(BuildTarget target) => _retries.StartIfRetryableAsync(target);

    /// <summary>
    /// Queues a build of each of <paramref name="paths"/> libddb reports buildable (one manifest call), in order.
    /// </summary>
    /// <returns>The builds queued (the buildable paths).</returns>
    public Task<IReadOnlyList<QueuedBuild>> QueueBuildableAsync(BuildTarget target, IReadOnlyList<string> paths,
        BuildOrigin? origin = null, CancellationToken ct = default) =>
        QueueWhereAsync(target, paths, b => b.CanBeBuilt(), origin, ct);

    /// <summary>
    /// Queues a build of each of <paramref name="paths"/> libddb reports buildable and not built (one manifest call)
    /// that no build task is for, in order: no artifacts, no pending marker that waits for files, no live build, and no
    /// unfinished build task of its own. What a file that came to its path by a move, a copy or a transfer needs: a
    /// build queued for the path it had is no build of the path it has now. A companion file is built by the build of
    /// its main file (libddb's <see cref="EntryBuild.Source"/>): the companions and their main file get one build,
    /// queued for the main file.
    /// </summary>
    /// <returns>The builds queued.</returns>
    public Task<IReadOnlyList<QueuedBuild>> QueueUnbuiltAsync(BuildTarget target, IReadOnlyList<string> paths,
        BuildOrigin? origin = null, CancellationToken ct = default) =>
        QueueUnbuiltCoreAsync(target, paths, afterFailure: true, origin, ct);

    /// <inheritdoc />
    public async Task<QueuedBuild?> QueueLeftUnbuiltAsync(BuildTarget target, string path, string? endedKey,
        BuildOrigin? origin, CancellationToken ct = default) =>
        await QueueUnbuiltCoreAsync(target, [path], afterFailure: true, origin, ct, endedKey) is [var queued] ? queued : null;

    /// <summary>
    /// Checks again the files of the folders <paramref name="touched"/> are in, after a remove or a move of them: libddb
    /// reads a main file again when a companion file of its folder goes or comes (the .dbf, .shx or .prj of a
    /// shapefile) and drops the build made with it, and the remove and the move do not say which entries they changed.
    /// Each file of those folders that libddb reports buildable and not built gets one build, as
    /// <see cref="QueueUnbuiltAsync"/> queues it, unless the last build task of it failed: that build is not repeated
    /// because another file of its folder changed. One listing of each folder (its own files, not the folders under it),
    /// and one manifest call for the files of the types libddb builds.
    /// </summary>
    /// <returns>The builds queued.</returns>
    public Task<IReadOnlyList<QueuedBuild>> QueueUnbuiltBesideAsync(BuildTarget target,
        IReadOnlyCollection<string> touched, CancellationToken ct = default)
    {
        var files = touched.Select(DatasetEntryLookup.ParentOf).Distinct(StringComparer.Ordinal)
            .SelectMany(folder => target.Ddb.FindSummaries(new EntryQuery(folder, Recursive: false)))
            .Where(e => e.Type != EntryType.Directory && _artifacts.IsBuildableType(e.Type))
            .Select(e => e.Path)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return QueueUnbuiltCoreAsync(target, files, afterFailure: false, null, ct);
    }

    // The builds of `paths` that are due, one per main file; `afterFailure` false leaves out a main file whose last
    // build task failed; `exceptKey` leaves out an entry that still has this build key
    private async Task<IReadOnlyList<QueuedBuild>> QueueUnbuiltCoreAsync(BuildTarget target,
        IReadOnlyList<string> paths, bool afterFailure, BuildOrigin? origin, CancellationToken ct,
        string? exceptKey = null)
    {
        if (paths.Count == 0)
            return [];

        var unbuilt = _artifacts.GetBuilds(target.Ddb, paths)
            .Where(b => b.CanBeBuilt() && b.Build!.State == BuildState.None &&
                        (exceptKey == null || b.Build.BuildKey != exceptKey))
            .GroupBy(MainFileOf, StringComparer.Ordinal)
            .ToArray();
        if (unbuilt.Length == 0)
            return [];

        // A task that has not finished builds the main file, whichever of its files it was queued for
        var active = await _jobIndex.GetActivePathsAsync(target.OrgSlug, target.DsSlug, HeavyToolIds.Build,
            [.. unbuilt.SelectMany(g => g.Select(b => b.Path).Append(g.Key)).Distinct(StringComparer.Ordinal)], ct);
        var due = unbuilt.Where(g => !active.Contains(g.Key) && !g.Any(b => active.Contains(b.Path))).ToArray();

        if (!afterFailure && due.Length > 0)
        {
            var latest = await _jobIndex.GetLatestJobsByPathAsync(target.OrgSlug, target.DsSlug, HeavyToolIds.Build,
                [.. due.Select(g => g.Key)], ct);
            due = [.. due.Where(g => !(latest.TryGetValue(g.Key, out var job) && job.State == FailedState.StateName))];
        }

        return await EnqueueAllAsync(target,
            [.. due.Select(g => g.FirstOrDefault(b => b.Path == g.Key) is { } main
                ? (main.Path, main.Hash, main.Build!.BuildKey)
                : (g.Key, g.First().Build!.Hash, g.First().Build!.BuildKey))],
            origin, ct);
    }

    // The file whose build an entry's build is: its main file for a companion file, else the entry itself
    private static string MainFileOf(EntryBuildArtifacts build) => build.Build?.Source ?? build.Path;

    private Task<IReadOnlyList<QueuedBuild>> QueueWhereAsync(BuildTarget target, IReadOnlyList<string> paths,
        Func<EntryBuildArtifacts, bool> due, BuildOrigin? origin, CancellationToken ct)
    {
        if (paths.Count == 0)
            return Task.FromResult<IReadOnlyList<QueuedBuild>>([]);

        // One build object per path, in input order (the build manifest)
        var buildable = _artifacts.GetBuilds(target.Ddb, paths)
            .Where(due)
            .Select(b => (b.Path, b.Hash, b.Build!.BuildKey))
            .ToArray();
        return EnqueueAllAsync(target, buildable, origin, ct);
    }

    // A build of each of `builds` (path, hash and build key), in order, after the dataset is flagged
    private async Task<IReadOnlyList<QueuedBuild>> EnqueueAllAsync(BuildTarget target,
        (string Path, string? Hash, string? BuildKey)[] builds, BuildOrigin? origin, CancellationToken ct)
    {
        if (builds.Length == 0)
            return [];

        var userId = await UserIdAsync(origin);
        await FlagPendingAsync(target);

        var queued = new List<QueuedBuild>(builds.Length);
        foreach (var (path, hash, buildKey) in builds)
        {
            ct.ThrowIfCancellationRequested();
            var jobId = Enqueue(target.Dataset, path, false, background: false,
                Payload(target, userId, origin, path, hash) with { BuildKey = buildKey });
            queued.Add(new QueuedBuild(path, hash, jobId));
        }

        _logger.LogInformation("Queued {Count} build(s) in {Org}/{Ds}", queued.Count, target.OrgSlug, target.DsSlug);
        return queued;
    }

    /// <summary>
    /// Queues the build of <paramref name="path"/> the caller decided on (its buildability and live-build checks
    /// are the caller's, as for the build endpoint).
    /// </summary>
    /// <returns>The job id.</returns>
    public Task<string> QueueAsync(BuildTarget target, string path, string? hash, bool force = false,
        BuildOrigin? origin = null) =>
        EnqueueAsync(target, origin, path, hash,
            payload => Enqueue(target.Dataset, path, force, background: false, payload));

    /// <summary>
    /// Queues the build of <paramref name="path"/> on the background queue, for an entry nobody waits for (the check
    /// for entries of an older layout): the same bookkeeping as <see cref="QueueAsync"/>, another queue and a
    /// capped number of threads.
    /// </summary>
    /// <returns>The job id.</returns>
    public Task<string> QueueRebuildAsync(BuildTarget target, string path, string? hash, BuildOrigin? origin = null) =>
        EnqueueAsync(target, origin, path, hash,
            payload => Enqueue(target.Dataset, path, false, background: true, payload));

    /// <summary>
    /// Queues the statistics of the COG of the built GeoRaster <paramref name="path"/> and of its uploaded file (a COG
    /// built before libddb wrote them next to it): no build, so the dataset is not flagged as having pending builds.
    /// </summary>
    /// <returns>The job id.</returns>
    public async Task<string> QueueRasterStatisticsAsync(BuildTarget target, string path, string? hash,
        BuildOrigin? origin = null)
    {
        var userId = await UserIdAsync(origin);
        return _jobs.EnqueueRasterStatistics(target.Dataset, path, Payload(target, userId, origin, path, hash));
    }

    /// <summary>Queues a build of the whole dataset (an import, a rescan).</summary>
    /// <returns>The job id.</returns>
    public Task<string> QueueDatasetAsync(BuildTarget target, bool force, BuildOrigin? origin = null) =>
        EnqueueAsync(target, origin, null, null,
            payload => Enqueue(target.Dataset, null, force, background: false, payload));

    /// <summary>
    /// Queues the build of an entry whose build libddb deferred (the pending-build coordinator, which runs inside a
    /// job under the dataset's build lock): on the background queue when <paramref name="background"/> is set, as
    /// <see cref="QueueRebuildAsync"/> does. The dataset is already flagged as having pending builds, which is
    /// how the entry was found, and <paramref name="payload"/> is the one the coordinator built for the entry.
    /// </summary>
    /// <returns>The job id.</returns>
    public string QueueDeferred(DatasetKey dataset, string path, bool background, IndexPayload payload) =>
        Enqueue(dataset, path, false, background, payload);

    private async Task<string?> UserIdAsync(BuildOrigin? origin) =>
        origin != null ? origin.UserId : await _requester.UserIdAsync();

    // The dataset is flagged before the job: a build that fails at once must find it flagged
    private async Task<string> EnqueueAsync(BuildTarget target, BuildOrigin? origin, string? path, string? hash,
        Func<IndexPayload, string> enqueue)
    {
        var userId = await UserIdAsync(origin);
        await FlagPendingAsync(target);
        return enqueue(Payload(target, userId, origin, path, hash));
    }

    // The one place that picks the job of a build: a build, or the background rebuild of an entry nobody waits for.
    // The build of an entry is queued with an open write record: a cancel at any moment is recorded where the build
    // marks its commit when it publishes its output (BuildCommit), so the two cannot both win
    private string Enqueue(DatasetKey dataset, string? path, bool force, bool background, IndexPayload payload)
    {
        if (path != null)
            payload = payload with { WriteRecordJson = payload.WriteRecordJson ?? new TaskWriteRecord().ToJson() };

        if (!background)
            return _jobs.EnqueueBuild(dataset, path, force, payload);

        ArgumentNullException.ThrowIfNull(path); // a background rebuild is always of an entry
        return _jobs.EnqueueRebuild(dataset, path, payload);
    }

    private Task FlagPendingAsync(BuildTarget target) =>
        _pending.SetDatasetHasPendingBuilds(target.OrgSlug, target.DsSlug, true);

    private static IndexPayload Payload(BuildTarget target, string? userId, BuildOrigin? origin, string? path,
        string? hash) =>
        new(target.OrgSlug, target.DsSlug, hash, userId, null, path, ParentJobId: origin?.ParentJobId);
}
