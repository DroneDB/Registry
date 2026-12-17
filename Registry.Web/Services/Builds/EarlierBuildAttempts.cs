using System;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Services.BuildNotifications;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Builds;

/// <summary>
/// The earlier succeeded build jobs of an entry in the job index. libddb defers a build that waits for files with a
/// normal return, so every attempt of such a build (an upload of the same file, a forced build, a rescan) ends succeeded
/// without building: the attempts before the last are what the lists must not show.
/// </summary>
public sealed class EarlierBuildAttempts
{
    private readonly IJobIndexQuery _jobs;
    private readonly IJobIndexWriter _jobWriter;

    public EarlierBuildAttempts(IJobIndexQuery jobs, IJobIndexWriter jobWriter)
    {
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _jobWriter = jobWriter ?? throw new ArgumentNullException(nameof(jobWriter));
    }

    /// <summary>
    /// Whether a build of the entry succeeded before <paramref name="build"/>: only then can its end be one more attempt
    /// of a build that waits. The row of this job already holds its final state (JobIndexStateFilter runs first), so it
    /// is one of the succeeded ones.
    /// </summary>
    public Task<bool> ExistAsync(FinishedBuildJob build, CancellationToken ct) =>
        build.Succeeded
            ? _jobs.HasSeveralSucceededJobsAsync(build.OrgSlug, build.DsSlug, HeavyToolIds.Build, build.Path, ct)
            : Task.FromResult(false);

    /// <summary>
    /// Removes the tasks of the earlier attempts of the build of <paramref name="build"/>'s entry under
    /// <paramref name="hash"/>, the one that just ended staying (<see cref="IJobIndexWriter.DeleteEarlierSucceededBuildsAsync"/>);
    /// returns how many were removed.
    /// </summary>
    public Task<int> RemoveAsync(FinishedBuildJob build, string hash, CancellationToken ct) =>
        _jobWriter.DeleteEarlierSucceededBuildsAsync(build.OrgSlug, build.DsSlug, build.Path, hash, ct);
}
