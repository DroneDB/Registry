using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Services.BuildNotifications;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Builds;

/// <summary>
/// What the end of an entry's build job (<see cref="FinishedBuildJob"/>) calls for, from one reading of libddb's verdict
/// about the entry (<see cref="IBuildOutcomeClassifier"/>: built, failed for good, or waiting for files it names):
/// <list type="bullet">
/// <item>a build that waits for files keeps one task. libddb defers such a build with a normal return, so every attempt
/// (an upload of the same file, a forced build, a rescan) ends succeeded without building; the tasks of the earlier
/// attempts are removed and the one that just ended is
/// the task the lists show waiting (<see cref="EarlierBuildAttempts"/>);</item>
/// <item>the outcome goes to the build notifications (<see cref="FinishedBuildReporter"/>);</item>
/// <item>a build that succeeded and left its entry unbuilt built a build key the entry no longer has: the georeference
/// sidecar of a model (a DJI Terra metadata.xml, an ODM coords.txt) arrived while it ran, and the build of the key it
/// gave was not queued then, because this one was running. One build of the entry is queued now
/// (<see cref="IUnbuiltBuildQueue"/>, for the same user), which builds the key the entry has. An entry left unbuilt under
/// the key its build was queued for gets none: libddb took what is in its build folder for a build that is not complete
/// (an empty file that a full disk or a power loss left), and every build of it would end the same way. It comes last: a
/// failure to queue is logged by the filter that calls this (StateFilterGuard), after the end was told.</item>
/// </list>
/// libddb is asked nothing when neither is due: no e-mail, and no earlier succeeded build of the entry.
/// </summary>
public sealed class FinishedBuildHandler
{
    private readonly DatasetSweep _datasets;
    private readonly IDdbManager _ddbManager;
    private readonly IBuildOutcomeClassifier _classifier;
    private readonly EarlierBuildAttempts _attempts;
    private readonly FinishedBuildReporter _reporter;
    private readonly IUnbuiltBuildQueue _unbuilt;
    private readonly ILogger<FinishedBuildHandler> _logger;

    public FinishedBuildHandler(DatasetSweep datasets, IDdbManager ddbManager, IBuildOutcomeClassifier classifier,
        EarlierBuildAttempts attempts, FinishedBuildReporter reporter, IUnbuiltBuildQueue unbuilt,
        ILogger<FinishedBuildHandler> logger)
    {
        _datasets = datasets ?? throw new ArgumentNullException(nameof(datasets));
        _ddbManager = ddbManager ?? throw new ArgumentNullException(nameof(ddbManager));
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _attempts = attempts ?? throw new ArgumentNullException(nameof(attempts));
        _reporter = reporter ?? throw new ArgumentNullException(nameof(reporter));
        _unbuilt = unbuilt ?? throw new ArgumentNullException(nameof(unbuilt));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Handles the end of <paramref name="build"/> when it is the final outcome of the entry's build.</summary>
    public async Task EndedAsync(FinishedBuildJob build, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);

        // Nobody to tell, no earlier attempt to remove and no build key left behind (only a success builds one): spare
        // the dataset lookup and the native calls
        if (!build.Succeeded && !_reporter.IsEnabled)
            return;

        var target = await OpenAsync(build.OrgSlug, build.DsSlug).ConfigureAwait(false);
        if (target == null)
            return;

        await ReportAsync(target.Ddb, build, ct).ConfigureAwait(false);
        if (build.Succeeded)
            await QueueLeftUnbuiltAsync(target, build, ct).ConfigureAwait(false);
    }

    // The outcome to the build notifications, and one task for a build that waits for files
    private async Task ReportAsync(IDDB ddb, FinishedBuildJob build, CancellationToken ct)
    {
        if (!_reporter.IsEnabled && !await _attempts.ExistAsync(build, ct).ConfigureAwait(false))
            return;

        var classified = _classifier.Classify(ddb, build.Path, build.Hash, build.Succeeded);
        if (classified == null)
        {
            _logger.LogDebug("Build job {JobId} of {Org}/{Ds}/{Path} did not end the build: nothing to tell",
                build.JobId, build.OrgSlug, build.DsSlug, build.Path);
            return;
        }

        if (classified.Outcome == BuildOutcome.WaitingForFiles)
        {
            var removed = await _attempts.RemoveAsync(build, classified.Hash, ct).ConfigureAwait(false);
            if (removed > 0)
                _logger.LogInformation(
                    "{Org}/{Ds}/{Path} still waits for files: removed the tasks of {Removed} earlier attempt(s)",
                    build.OrgSlug, build.DsSlug, build.Path, removed);
        }

        await _reporter.ReportAsync(build, classified, ddb.DatasetFolderPath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The failed entry build <paramref name="jobId"/> runs again (<see cref="FinishedBuildReporter.ReportRunAgainAsync"/>).
    /// </summary>
    public Task RunAgainAsync(string jobId, CancellationToken ct) => _reporter.ReportRunAgainAsync(jobId, ct);

    // The build of the entry under the key it has now, when the build that ended left it unbuilt: the queue skips an entry
    // that is built, waits for files, or has a build task (this job's row is final already)
    private async Task QueueLeftUnbuiltAsync(BuildTarget target, FinishedBuildJob build, CancellationToken ct)
    {
        var queued = await _unbuilt
            .QueueLeftUnbuiltAsync(target, build.Path, build.BuildKey, new BuildOrigin(build.UserId), ct)
            .ConfigureAwait(false);
        if (queued != null)
            _logger.LogInformation(
                "Build job {JobId} of {Org}/{Ds}/{Path} left the entry unbuilt (its build key changed while it ran): queued {NewJobId}",
                build.JobId, build.OrgSlug, build.DsSlug, build.Path, queued.JobId);
    }

    private async Task<BuildTarget?> OpenAsync(string orgSlug, string dsSlug)
    {
        var dataset = await _datasets.FindAsync(orgSlug, dsSlug).ConfigureAwait(false);
        if (dataset?.Organization == null)
            return null;

        try
        {
            return new BuildTarget(_ddbManager.Open(orgSlug, dataset.InternalRef),
                new DatasetKey(orgSlug, dataset.InternalRef), orgSlug, dsSlug);
        }
        catch (DirectoryNotFoundException)
        {
            // Deleted since: its builds concern nobody
            return null;
        }
    }
}
