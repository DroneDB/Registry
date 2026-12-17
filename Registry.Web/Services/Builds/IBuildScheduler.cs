using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports.DroneDB;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Builds;

/// <summary>The dataset whose entries are built: its index, how a job names it, its slugs (job index, cache).</summary>
public sealed record BuildTarget(IDDB Ddb, DatasetKey Dataset, string OrgSlug, string DsSlug)
{
    /// <summary>The dataset a request resolved.</summary>
    public static BuildTarget Of(DatasetAccess access, string orgSlug, string dsSlug) =>
        new(access.Ddb, access.Key, orgSlug, dsSlug);
}

/// <summary>
/// Who the builds are for: the user they run as (null: the service) and the task they belong to. Null for a
/// scheduler call means the requester of the host (<see cref="IBuildRequester"/>: the signed-in user of a
/// request; nobody in a job host).
/// </summary>
public sealed record BuildOrigin(string? UserId, string? ParentJobId = null)
{
    /// <summary>The automatic builds Registry starts itself (the completeness sweep).</summary>
    public static BuildOrigin Service { get; } = new(MagicStrings.AutoBuildServiceUserId);

    /// <summary>
    /// The builds a task queues as its children (what it added or rescanned): the task list folds them under the
    /// task, and a build that fails is a failed build of its own, not a failure of the task.
    /// </summary>
    public static BuildOrigin ChildOf(string taskJobId) => new(null, taskJobId);
}

/// <summary>
/// Queues the build that the end of an entry's build calls for when it left its entry unbuilt because the build key of
/// the entry changed while it ran (<see cref="FinishedBuildHandler"/>).
/// </summary>
public interface IUnbuiltBuildQueue
{
    /// <summary>
    /// Queues a build of <paramref name="path"/> for <paramref name="origin"/> when it is due (libddb reports it buildable
    /// and not built, and no build task is for it) and its build key is not <paramref name="endedKey"/>, the one the build
    /// that just ended was queued for. A build that succeeded and left the entry unbuilt under the same key would do so
    /// again, without end. With a null <paramref name="endedKey"/> (the job carries none) one build is queued: it
    /// carries its key, so its own end decides.
    /// </summary>
    /// <returns>The build queued; null when none is due.</returns>
    Task<QueuedBuild?> QueueLeftUnbuiltAsync(BuildTarget target, string path, string? endedKey, BuildOrigin? origin,
        CancellationToken ct = default);
}

/// <summary>A build job queued for an entry.</summary>
public sealed record QueuedBuild(string Path, string? Hash, string JobId);

/// <summary>
/// The observation the pending-build coordinator reads (<see cref="BuildPendingService"/>): the dataset may have
/// builds that wait or fail, so its next sweep looks at it.
/// </summary>
public interface IPendingBuildFlag
{
    /// <summary>Records whether <paramref name="orgSlug"/>/<paramref name="dsSlug"/> may have pending builds.</summary>
    Task SetDatasetHasPendingBuilds(string orgSlug, string dsSlug, bool hasPending);
}

/// <summary>
/// The start of the pending-build retries of a dataset (<see cref="BuildPendingService"/>) when entries arrive:
/// libddb makes the builds that waited for an added file due, and nothing else would retry them before the sweep.
/// </summary>
public interface IPendingBuildRetry
{
    /// <summary>
    /// Starts the pending-build coordinator of <paramref name="target"/> when libddb reports pending work a retry can
    /// progress and no coordinator of the dataset is live. Never throws: a failure is logged and the sweep retries.
    /// </summary>
    /// <returns>The coordinator's job id, or null when none was started.</returns>
    Task<string?> StartIfRetryableAsync(BuildTarget target);
}

/// <summary>The default requester of builds queued without a <see cref="BuildOrigin"/>.</summary>
public interface IBuildRequester
{
    /// <summary>The id of the user the builds run as, or null for the service.</summary>
    Task<string?> UserIdAsync();
}
