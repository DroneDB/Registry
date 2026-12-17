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
/// The background jobs of a dataset entry started by an object request: the build a file needs after a move gave it
/// another extension (queued by <see cref="BuildScheduler"/>), the withdrawal of the builds of entries that left their
/// path, and the mask-borders job.
/// Buildability and the live-build check come from libddb's build manifest; the jobs run as the current
/// user.
/// </summary>
public sealed class EntryJobs
{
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

    /// <summary>
    /// Queues a build of <paramref name="entry"/> when it is buildable, no build of it runs and none of
    /// <paramref name="queued"/> (the builds the caller has just queued) is the build of its main file.
    /// </summary>
    /// <returns>
    /// The path the queued build is of (the main file when the entry is a sidecar), or null when none was queued.
    /// </returns>
    public async Task<string?> RebuildIfBuildableAsync(DatasetAccess access, string orgSlug, string dsSlug, Entry entry,
        IReadOnlyCollection<QueuedBuild> queued)
    {
        var build = _artifacts.GetBuild(access.Ddb, entry.Path);
        if (!build.CanBeBuilt() || build.HasLiveBuild() ||
            queued.Any(b => b.Path == entry.Path || b.Path == build.Build?.Source))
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
