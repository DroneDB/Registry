using System;
using Hangfire.Common;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Jobs;

/// <summary>What a dataset job does.</summary>
public enum DdbJobKind
{
    Build,
    RebuildInBackground,
    BuildPending,
    Cleanup,
    MaskBorders,
    GenerateThumbnail,
    BuildRasterStatistics
}

/// <summary>
/// The job types the Registry indexes, each job of which has a task row. A job of one of them is a task, also when its
/// row is gone; every other job exists only in the job store.
/// </summary>
public static class IndexedJobTypes
{
    public static bool Includes(Job? job) =>
        // The thumbnail job is the one dataset job that was never queued as a task
        IsHeavyTask(job) || DdbJobDescriptor.Of(job) is { Kind: not DdbJobKind.GenerateThumbnail };

    /// <summary>Whether <paramref name="job"/> runs a heavy tool.</summary>
    public static bool IsHeavyTask(Job? job) =>
        job?.Type == typeof(HeavyTaskJobWrapper) && job.Method.Name == nameof(HeavyTaskJobWrapper.Run);
}

/// <summary>
/// The kind and entry path of a dataset job, for the filters that act on build jobs. It knows both
/// shapes: <see cref="DdbJobs"/> and the jobs stored by earlier releases (<see cref="HangfireUtils"/>),
/// so a filter never matches method names or argument positions itself.
/// </summary>
/// <param name="Kind">What the job does.</param>
/// <param name="Path">The entry it works on (build, mask borders, thumbnail), or null.</param>
public readonly record struct DdbJobDescriptor(DdbJobKind Kind, string? Path)
{
    /// <summary>The descriptor of <paramref name="job"/>, or null when it is not a dataset job.</summary>
    public static DdbJobDescriptor? Of(Job? job)
    {
        if (job?.Method == null || KindOf(job.Type, job.Method.Name) is not { } kind)
            return null;

        // DdbJobs: (orgSlug, internalRef, path, ...); the jobs of earlier releases: (IDDB ddb, path, ...)
        return new DdbJobDescriptor(kind, HasPath(kind) ? Arg(job, job.Type == typeof(DdbJobs) ? 2 : 1) : null);
    }

    /// <summary>
    /// The descriptor of the job named by the <paramref name="methodDisplay"/> of its job index row (Hangfire's
    /// <c>Type.Method</c> text of the job), without a path (the row has its own), or null when the text names no
    /// dataset job: the row of another tool, or one that stored no text. It knows the same jobs as <see cref="Of"/>,
    /// whichever shape the job was stored in.
    /// </summary>
    public static DdbJobDescriptor? OfDisplay(string? methodDisplay)
    {
        var dot = methodDisplay?.LastIndexOf('.') ?? -1;
        if (dot < 0)
            return null;

        var type = methodDisplay![..dot] switch
        {
            nameof(DdbJobs) => typeof(DdbJobs),
            nameof(HangfireUtils) => typeof(HangfireUtils),
            _ => null
        };
        return type != null && KindOf(type, methodDisplay[(dot + 1)..]) is { } kind
            ? new DdbJobDescriptor(kind, null)
            : null;
    }

    /// <summary>Whether <paramref name="methodDisplay"/> (see <see cref="OfDisplay"/>) names a background rebuild.</summary>
    public static bool IsBackgroundRebuildDisplay(string? methodDisplay) =>
        OfDisplay(methodDisplay) is { IsBackgroundRebuild: true };

    private static DdbJobKind? KindOf(Type type, string method)
    {
        if (type == typeof(DdbJobs))
        {
            return method switch
            {
                nameof(DdbJobs.Build) => DdbJobKind.Build,
                nameof(DdbJobs.RebuildInBackground) => DdbJobKind.RebuildInBackground,
                nameof(DdbJobs.BuildPending) => DdbJobKind.BuildPending,
                nameof(DdbJobs.Cleanup) => DdbJobKind.Cleanup,
                nameof(DdbJobs.MaskBorders) => DdbJobKind.MaskBorders,
                nameof(DdbJobs.GenerateThumbnail) => DdbJobKind.GenerateThumbnail,
                nameof(DdbJobs.BuildRasterStatistics) => DdbJobKind.BuildRasterStatistics,
                _ => null
            };
        }

        if (type == typeof(HangfireUtils))
        {
            return method switch
            {
                nameof(HangfireUtils.BuildWrapper) => DdbJobKind.Build,
                nameof(HangfireUtils.BuildPendingWrapper) => DdbJobKind.BuildPending,
                nameof(HangfireUtils.CleanupWrapper) => DdbJobKind.Cleanup,
                nameof(HangfireUtils.MaskBordersWrapper) => DdbJobKind.MaskBorders,
                nameof(HangfireUtils.GenerateThumbnailWrapper) => DdbJobKind.GenerateThumbnail,
                _ => null
            };
        }

        return null;
    }

    // The jobs of one entry; the pending-build job and the cleanup work on the whole dataset
    private static bool HasPath(DdbJobKind kind) => kind is not (DdbJobKind.BuildPending or DdbJobKind.Cleanup);

    /// <summary>Whether the job builds (an entry, the whole dataset or the pending entries).</summary>
    public bool IsBuild => Kind is DdbJobKind.Build or DdbJobKind.RebuildInBackground or DdbJobKind.BuildPending;

    /// <summary>
    /// Whether the job builds the entry at <see cref="Path"/> itself (a build, a background rebuild): when it fails
    /// with an error libddb retries, the entry keeps its pending marker and the pending-build coordinator retries it.
    /// </summary>
    public bool BuildsEntry => Kind is DdbJobKind.Build or DdbJobKind.RebuildInBackground;

    /// <summary>
    /// Whether the job is low-priority work on the build of an entry no user waits for (the rebuilds queue): the build
    /// of an entry of an older layout, or the statistics of a COG built before libddb wrote them.
    /// </summary>
    public bool IsBackgroundRebuild => Kind is DdbJobKind.RebuildInBackground or DdbJobKind.BuildRasterStatistics;

    /// <summary>
    /// Whether the job runs a native build inline and so belongs on the builds queue (the background rebuild builds
    /// too, but on its own queue, <see cref="IsBackgroundRebuild"/>).
    /// </summary>
    public bool RunsNativeBuild => Kind is DdbJobKind.Build or DdbJobKind.MaskBorders;

    /// <summary>
    /// The queue whose workers run the job: <see cref="JobQueues.Rebuilds"/> for a background rebuild,
    /// <see cref="JobQueues.Builds"/> for a job that runs a native build, null for a job that keeps the queue it was
    /// enqueued with.
    /// </summary>
    public string? Queue => IsBackgroundRebuild ? JobQueues.Rebuilds : RunsNativeBuild ? JobQueues.Builds : null;

    private static string? Arg(Job job, int index) => job.Args.Count > index ? job.Args[index] as string : null;
}
