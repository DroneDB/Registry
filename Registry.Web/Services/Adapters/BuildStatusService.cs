using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Registry.Ports.DroneDB;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Default <see cref="IBuildStatusService"/> implementation. Combines the
/// Hangfire job index (for "building", "queued" and "failed") with libddb's build manifest
/// (buildability, the pending marker with the missing dependency names and whether it awaits them,
/// and completeness for the default "ready" state) into a single per-entry status,
/// and lists the artifacts that exist (<see cref="EntryDto.Artifacts"/>).
/// A build task of an entry is one queued for its path or for another file whose build is its build (a companion file
/// whose upload queued the build of its main file, see <see cref="BuildTasksOfAsync"/>).
/// A listing costs one native call (the manifest of the listed entries), one read of the unfinished build tasks of the
/// listed folders, one more native call only when such a task was queued for a file the listing did not ask the
/// manifest about, and one read of the latest build jobs of the entries that are not built, whatever the number of
/// entries. A background rebuild that has not started processing gives no status (see <see cref="AnnotateAsync"/>).
/// </summary>
public class BuildStatusService : IBuildStatusService
{
    private const string BuildToolId = HeavyToolIds.Build;

    private readonly IJobIndexQuery _jobIndexQuery;
    private readonly IBuildArtifactResolver _artifacts;
    private readonly IUrlBuilder _urls;
    private readonly ILogger<BuildStatusService> _logger;

    public BuildStatusService(IJobIndexQuery jobIndexQuery, IBuildArtifactResolver artifacts, IUrlBuilder urls,
        ILogger<BuildStatusService> logger)
    {
        _jobIndexQuery = jobIndexQuery;
        _artifacts = artifacts;
        _urls = urls;
        _logger = logger;
    }

    public async Task AnnotateAsync(string orgSlug, string dsSlug, IDDB ddb, IReadOnlyList<EntryDto> entries)
    {
        // Only the types libddb builds (DDBGetEntryTypes) can have a build: images, videos, markdown, ... make
        // no native call
        var candidates = entries.Where(e => _artifacts.IsBuildableType(e.Type)).ToList();
        if (candidates.Count == 0)
            return;

        var buildByPath = GetBuildsSafe(ddb, [.. candidates.Select(e => e.Path)]);
        if (buildByPath == null)
            return;

        // The artifacts that exist, from the same manifest call
        foreach (var entry in candidates)
        {
            if (buildByPath.TryGetValue(entry.Path, out var build) &&
                _urls.ArtifactLinks(orgSlug, dsSlug, build) is { Count: > 0 } links)
                entry.Artifacts = [.. links];
        }

        var buildable = candidates
            .Where(e => buildByPath.TryGetValue(e.Path, out var build) && build.CanBeBuilt())
            .ToList();
        if (buildable.Count == 0)
            return;

        // A background rebuild that only waits for its turn is not a build in progress: the entry is usable and is
        // judged as if no job were active (and it is not "queued" either: nothing waits for it). A build task that a
        // worker runs is "building", one that waits for its turn is "queued"
        var tasksByPath = await BuildTasksOfAsync(orgSlug, dsSlug, ddb, buildByPath, buildable);

        var withoutTask = new List<EntryDto>();
        var waitingRebuildOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in buildable)
        {
            var tasks = tasksByPath[entry.Path].ToList();
            var counted = tasks.Where(j => !IsWaitingBackgroundRebuild(j)).ToList();
            if (counted.Any(j => j.State == ProcessingState.StateName))
                entry.BuildStatus = EntryBuildStatuses.Building;
            else if (counted.Count > 0)
                entry.BuildStatus = EntryBuildStatuses.Queued;
            else
            {
                withoutTask.Add(entry);
                if (tasks.Count > 0)
                    waitingRebuildOnly.Add(entry.Path);
            }
        }

        if (withoutTask.Count == 0)
            return;

        // "failed" or "notBuilt": decided by the latest build job, read only for these entries
        var unfinished = new List<EntryDto>();

        foreach (var entry in withoutTask)
        {
            var build = buildByPath[entry.Path].Build!;
            if (HasPendingMarker(build))
            {
                entry.BuildStatus = EntryBuildStatuses.Pending;
                entry.BuildMissingDependencies = [.. build.MissingDependencies];
                entry.BuildAwaitingFiles = build.AwaitingFiles;
            }
            else if (build.State != BuildState.Complete && !waitingRebuildOnly.Contains(entry.Path))
                unfinished.Add(entry);
            // else ready: the default state, nothing to transmit
        }

        if (unfinished.Count == 0)
            return;

        var latestJobByPath = await _jobIndexQuery.GetLatestJobsByPathAsync(orgSlug, dsSlug, BuildToolId,
            unfinished.Select(e => e.Path).ToArray());

        // No task builds it and none will by itself: the last build failed, or nothing queued one
        foreach (var entry in unfinished)
            entry.BuildStatus = latestJobByPath.TryGetValue(entry.Path, out var latest) &&
                                latest.State == FailedState.StateName
                ? EntryBuildStatuses.Failed
                : EntryBuildStatuses.NotBuilt;
    }

    public async Task<string?> GetStatusAsync(string orgSlug, string dsSlug, IDDB ddb, string path, EntryType type)
    {
        var entry = new EntryDto { Path = path, Type = type };
        await AnnotateAsync(orgSlug, dsSlug, ddb, [entry]);
        return entry.BuildStatus;
    }

    // The background rebuild of an entry made with an older layout (the rebuilds queue serves one at a time, so it
    // can wait for days) that has not started: an entry that opens fine has no build to show
    private static bool IsWaitingBackgroundRebuild(ActiveJob job) =>
        job.State != ProcessingState.StateName && DdbJobDescriptor.IsBackgroundRebuildDisplay(job.MethodDisplay);

    // A pending marker: libddb reports "pending", or "building" (the lock wins) with the marker's
    // missing dependencies while a build that was deferred runs again outside a build job
    private static bool HasPendingMarker(EntryBuild build) =>
        build.State == BuildState.Pending ||
        (build.State == BuildState.Building && build.MissingDependencies.Count > 0);

    /// <summary>
    /// The unfinished build tasks of each of <paramref name="buildable"/>, by its path: the tasks queued for its path,
    /// and those queued for another file whose build is its build (the same build key in libddb's build manifest, the
    /// answer that also names the main file of a companion file): the upload of a .dbf queues the build of the .dbf,
    /// which builds its .shp, and a file of the same content shares its build. A companion file is beside its main file
    /// (libddb finds the companions of a file in its folder), so the tasks read are those of the files of the folders of
    /// <paramref name="buildable"/>; the files among them that the listing did not ask the manifest about cost one more
    /// manifest call. A file of the same content in another folder is not looked for.
    /// </summary>
    private async Task<ILookup<string, ActiveJob>> BuildTasksOfAsync(string orgSlug, string dsSlug, IDDB ddb,
        Dictionary<string, EntryBuildArtifacts> buildByPath, List<EntryDto> buildable)
    {
        var folders = buildable.Select(e => DatasetEntryLookup.ParentOf(e.Path)).Distinct(StringComparer.Ordinal)
            .ToArray();
        var tasks = await _jobIndexQuery.GetActiveJobsInFoldersAsync(orgSlug, dsSlug, BuildToolId, folders);
        if (tasks.Count == 0)
            return Array.Empty<(string Path, ActiveJob Task)>().ToLookup(p => p.Path, p => p.Task);

        // The build key of each file a task was queued for
        var keyOf = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (path, build) in buildByPath)
            keyOf[path] = build.Build?.BuildKey;
        var unknown = tasks.Select(t => t.Path).Where(p => !keyOf.ContainsKey(p)).Distinct(StringComparer.Ordinal)
            .ToArray();
        if (unknown.Length > 0 && GetBuildsSafe(ddb, unknown) is { } more)
            foreach (var (path, build) in more)
                keyOf[path] = build.Build?.BuildKey;

        var entriesByKey = buildable
            .Select(e => (e.Path, Key: buildByPath[e.Path].Build!.BuildKey))
            .Where(e => e.Key != null)
            .ToLookup(e => e.Key!, e => e.Path, StringComparer.Ordinal);
        var listed = buildable.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);

        return tasks
            .SelectMany(task =>
            {
                var built = keyOf.GetValueOrDefault(task.Path) is { } key
                    ? entriesByKey[key].ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                if (listed.Contains(task.Path))
                    built.Add(task.Path);
                return built.Select(path => (Path: path, Task: task));
            })
            .ToLookup(p => p.Path, p => p.Task, StringComparer.Ordinal);
    }

    private Dictionary<string, EntryBuildArtifacts>? GetBuildsSafe(IDDB ddb, string[] paths)
    {
        try
        {
            return _artifacts.GetBuilds(ddb, paths.Distinct().ToArray())
                .GroupBy(s => s.Path)
                .ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot determine the build status of {Count} entries", paths.Length);
            return null;
        }
    }
}
