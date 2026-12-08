using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Builds;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The background jobs of a dataset entry started by an object request: the rebuilds an entry needs after a move
/// or after a sidecar was removed or moved (queued by <see cref="BuildScheduler"/>), the withdrawal of the builds of
/// entries that left their path, and the mask-borders job.
/// Buildability and the live-build check come from libddb's build manifest; the jobs run as the current
/// user.
/// </summary>
public sealed class EntryJobs
{
    // Main files a .prj sidecar georeferences
    private static readonly HashSet<string> SidecarMainExtensions =
        new([".shp", ".dxf", ".dwg"], StringComparer.OrdinalIgnoreCase);

    private readonly IBuildArtifactResolver _artifacts;
    private readonly BuildScheduler _builds;
    private readonly IAuthManager _authManager;
    private readonly IBackgroundJobsProcessor _jobs;
    private readonly IJobIndexQuery _jobIndex;
    private readonly ILogger<EntryJobs> _logger;

    public EntryJobs(IBuildArtifactResolver artifacts, BuildScheduler builds, IAuthManager authManager,
        IBackgroundJobsProcessor jobs, IJobIndexQuery jobIndex, ILogger<EntryJobs> logger)
    {
        _artifacts = artifacts;
        _builds = builds;
        _authManager = authManager;
        _jobs = jobs;
        _jobIndex = jobIndex;
        _logger = logger;
    }

    /// <summary>Queues a build of <paramref name="entry"/> when it is buildable and no build of it runs.</summary>
    /// <returns>
    /// The path the queued build is of (the main file when the entry is a sidecar), or null when none was queued.
    /// </returns>
    public async Task<string?> RebuildIfBuildableAsync(DatasetAccess access, string orgSlug, string dsSlug, Entry entry)
    {
        var build = _artifacts.GetBuild(access.Ddb, entry.Path);
        if (!build.CanBeBuilt() || build.HasLiveBuild())
            return null;

        await _builds.QueueAsync(BuildTarget.Of(access, orgSlug, dsSlug), entry.Path, entry.Hash);
        return build.Build?.Source ?? entry.Path;
    }

    /// <summary>
    /// Withdraws the builds queued for <paramref name="paths"/> that left the dataset of <paramref name="access"/>, and
    /// for the files under them, that no worker has started: a build is queued for the path of its entry, so it would
    /// fail on a path the index no longer has. A build of a file that is still at its path (one that arrived in a moved
    /// folder after its copy was made) stays, and so does a build that a worker has started: it ends without building
    /// when it finds its entry gone (<see cref="DdbJobs.BuildNow"/>).
    /// </summary>
    public async Task WithdrawBuildsAsync(DatasetAccess access, string orgSlug, string dsSlug,
        IReadOnlyCollection<string> paths)
    {
        var builds = await _jobIndex.GetActiveUnderAsync(orgSlug, dsSlug, HeavyToolIds.Build, paths);
        foreach (var build in builds.Where(b => b.Path != null && !access.Ddb.EntryExists(b.Path)))
        {
            if (TaskCanceller.DeleteIfNotStarted(_jobs, build.JobId, _logger))
                _logger.LogInformation("Withdrew build {JobId} of '{Path}' in {OrgSlug}/{DsSlug}: the entry left the path",
                    build.JobId, build.Path, orgSlug, dsSlug);
        }
    }

    /// <summary>
    /// A .prj gives its shapefile or CAD drawing a coordinate system. Removing or moving it makes DroneDB re-read
    /// the main file (with the CRS it has now, or local without one) and drop its stale vector artifacts, so the main
    /// file needs a rebuild now rather than at the next nightly completeness sweep. Failures are logged, never thrown.
    /// </summary>
    /// <param name="changedPaths">The removed paths, or the old and the new path of a moved file; only a .prj counts.</param>
    /// <param name="alreadyQueued">A main file whose build the caller has queued, which is not queued again.</param>
    public async Task RebuildAfterSidecarChangeAsync(DatasetAccess access, string orgSlug, string dsSlug,
        IEnumerable<string> changedPaths, string? alreadyQueued = null)
    {
        var ddb = access.Ddb;
        var prjs = changedPaths.Where(p => p.EndsWith(".prj", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (prjs.Length == 0) return;

        // One build per main file: a .prj renamed in letter case has the same one at both paths
        var queued = new HashSet<string>(StringComparer.Ordinal);
        if (alreadyQueued != null)
            queued.Add(alreadyQueued);

        foreach (var prj in prjs)
        {
            EntrySummary[] mains;
            IReadOnlyList<EntryBuildArtifacts> builds;
            try
            {
                // Every casing of the main file's extension: one listing of the .prj's folder
                // (the native pattern ignores ASCII case), then one build manifest call
                var slash = prj.LastIndexOf('/');
                var folder = slash < 0 ? string.Empty : prj[..slash];
                var stem = Path.GetFileNameWithoutExtension(prj[(slash + 1)..]);
                mains = ddb.FindSummaries(new EntryQuery(folder, false, stem + ".*"))
                    .Where(e => Path.GetFileNameWithoutExtension(e.Path) == stem &&
                                SidecarMainExtensions.Contains(Path.GetExtension(e.Path)))
                    .ToArray();
                builds = mains.Length == 0 ? [] : _artifacts.GetBuilds(ddb, mains.Select(e => e.Path).ToArray());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cannot look up the main file of {Prj}", prj);
                continue;
            }

            for (var i = 0; i < mains.Length; i++)
            {
                var mainPath = mains[i].Path;
                try
                {
                    if (!builds[i].CanBeBuilt() || !queued.Add(mainPath)) continue;

                    var jobId = await _builds.QueueAsync(BuildTarget.Of(access, orgSlug, dsSlug), mainPath,
                        mains[i].Hash);
                    _logger.LogInformation("Rebuilding {MainPath} after a change to {Prj} (job {JobId})",
                        mainPath, prj, jobId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Cannot enqueue the rebuild of {MainPath} after a change to {Prj}",
                        mainPath, prj);
                }
            }
        }
    }

    /// <summary>
    /// Queues the mask-borders job of <paramref name="entry"/> into <paramref name="outputPath"/>, which replaces an
    /// existing file only with <paramref name="overwrite"/>.
    /// </summary>
    /// <returns>The job id.</returns>
    public async Task<string> EnqueueMaskBordersAsync(DatasetAccess access, string orgSlug, string dsSlug,
        Entry entry, string outputPath, int nearDist, bool white, bool overwrite = false)
    {
        var user = await _authManager.GetCurrentUser();
        // The job declares the file it writes, as a heavy task does: the runner refuses a task that would write it while
        // the job waits or runs (FR-XC-25)
        var meta = new IndexPayload(orgSlug, dsSlug, entry.Hash, user?.Id, null, entry.Path,
            OutputPathsJson: JsonSerializer.Serialize(new[] { outputPath }));
        return _jobs.EnqueueMaskBorders(access.Key, entry.Path, outputPath, nearDist, white, overwrite, meta);
    }

    /// <summary>
    /// Refuses a second job of <paramref name="methodName"/> on <paramref name="path"/> while one waits or runs, and a
    /// job whose output <paramref name="outputPath"/> an unfinished task of the dataset writes (the Mask Borders heavy
    /// task, or another job that declares it; letter case ignored, D-040): the 409 the runner gives a task (FR-XC-25).
    /// </summary>
    /// <exception cref="ConflictException">One is queued, scheduled or running.</exception>
    public async Task EnsureNoActiveJobAsync(string orgSlug, string dsSlug, string path, string methodName,
        string outputPath, CancellationToken ct = default)
    {
        var jobs = await _jobIndex.GetByOrgDsAsync(orgSlug, dsSlug, 0, 1000, ct);
        var active = jobs.FirstOrDefault(j =>
            j.Path == path &&
            TaskStateCatalog.Active.Contains(j.CurrentState) &&
            j.MethodDisplay != null && j.MethodDisplay.Contains(methodName, StringComparison.Ordinal));

        if (active != null)
            throw new ConflictException($"A {methodName} operation is already in progress for '{path}'");

        foreach (var task in await _jobIndex.GetActiveOutputsAsync(orgSlug, dsSlug, ct))
        {
            if (task.Paths.Contains(outputPath, HeavyToolPaths.Comparer))
                throw new ConflictException(HeavyToolPaths.OutputInUseMessage(outputPath));
        }
    }
}
