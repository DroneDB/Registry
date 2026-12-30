using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire.States;
using Registry.Web.Models.Email;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.BuildNotifications;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Services.RemoteImport;
using Registry.Web.Services.Teams;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What an administrator looks for among the jobs that are no task.</summary>
public enum SystemJobType
{
    Recurring,
    Email,
    Cleanup,
    Other
}

/// <param name="Name">What the job does, readable.</param>
/// <param name="Parameter">What it does it to: a dataset, a recipient, a recurring job.</param>
public sealed record SystemJobDescription(SystemJobType Type, string Name, string? Parameter);

/// <summary>The type, name and main parameter of a system job.</summary>
public static class SystemJobs
{
    public const string Requeue = "requeue";
    public const string Delete = "delete";

    private sealed record Known(SystemJobType Type, string Name,
        Func<IReadOnlyList<object?>, string?>? Parameter = null);

    // By the "Type.Method" text of the job, which is known also for a job that can not be loaded
    private static readonly Dictionary<string, Known> Jobs = new(StringComparer.Ordinal)
    {
        [Key(nameof(SendEmailJob), nameof(SendEmailJob.SendAsync))] = new(SystemJobType.Email, "Send e-mail",
            args => args is [EmailMessage message, ..] ? string.Join(", ", message.To.Select(a => a.Address)) : null),
        [Key(nameof(BuildNotificationDigestJob), nameof(BuildNotificationDigestJob.SendAsync))] =
            new(SystemJobType.Email, "Send build notification digest", First),

        [Key(nameof(DatasetCleanupService), nameof(DatasetCleanupService.CleanupDeletedAsync))] =
            new(SystemJobType.Cleanup, "Delete the files of a deleted dataset", args => Path(args, 0, 1)),
        [Key(nameof(CreatedDatasetRollbackJob), nameof(CreatedDatasetRollbackJob.DeleteAsync))] =
            new(SystemJobType.Cleanup, "Delete the dataset of a rolled back task", First),
        [Key(nameof(FileJobs), nameof(FileJobs.Delete))] = new(SystemJobType.Cleanup, "Delete a file", First),
        [Key(nameof(HangfireUtils), nameof(HangfireUtils.SafeDelete))] =
            new(SystemJobType.Cleanup, "Delete a file", First),
        [Key(nameof(ExpiredRecurringJobsSweep), nameof(ExpiredRecurringJobsSweep.Run))] =
            new(SystemJobType.Cleanup, "Remove abandoned recurring jobs"),
        [Key(nameof(HangfireUtils), nameof(HangfireUtils.CleanupExpiredJobs))] =
            new(SystemJobType.Cleanup, "Remove abandoned recurring jobs"),
        [Key(nameof(OrphanedDatasetCleanupService),
                nameof(OrphanedDatasetCleanupService.CleanupOrphanedFoldersAsync))] =
            new(SystemJobType.Cleanup, "Remove orphaned dataset folders"),
        [Key(nameof(JobIndexCleanupService), nameof(JobIndexCleanupService.CleanupOldJobIndicesAsync))] =
            new(SystemJobType.Cleanup, "Remove old task history"),
        [Key(nameof(RecurringDatasetCleanupService), nameof(RecurringDatasetCleanupService.CleanupAllDatasetsAsync))] =
            new(SystemJobType.Cleanup, "Clean up the datasets"),
        [Key(nameof(RecurringCacheCleanupService), nameof(RecurringCacheCleanupService.CleanupCache))] =
            new(SystemJobType.Cleanup, "Clean up the cache"),
        [Key(nameof(AbandonedShareBatchesService), nameof(AbandonedShareBatchesService.RollbackAbandonedAsync))] =
            new(SystemJobType.Cleanup, "Roll back abandoned share batches"),
        [Key(nameof(TeamCleanupService), nameof(TeamCleanupService.CleanupAsync))] =
            new(SystemJobType.Cleanup, "Remove old account log records"),

        [Key(nameof(JobIndexSyncService), nameof(JobIndexSyncService.SyncJobIndexStates))] =
            new(SystemJobType.Other, "Synchronize task states"),
        [Key(nameof(IndexedJobPublicationRecoveryService),
                nameof(IndexedJobPublicationRecoveryService.RecoverPublications))] =
            new(SystemJobType.Other, "Recover interrupted task submissions"),
        [Key(nameof(BuildPendingService), nameof(BuildPendingService.ProcessPendingBuilds))] =
            new(SystemJobType.Other, "Queue pending builds"),
        [Key(nameof(ArtifactCompletenessCheckerService),
                nameof(ArtifactCompletenessCheckerService.CheckAndQueueAsync))] =
            new(SystemJobType.Other, "Check build artifacts"),
        [Key(nameof(IndexReconciliationService), nameof(IndexReconciliationService.ReconcileAllDatasetsAsync))] =
            new(SystemJobType.Other, "Reconcile dataset indexes"),
        [Key(nameof(IUpdateCheckService), nameof(IUpdateCheckService.CheckForUpdatesAsync))] =
            new(SystemJobType.Other, "Check for updates"),
        [Key(nameof(IndexRescanService), nameof(IndexRescanService.SubmitAsync))] =
            new(SystemJobType.Other, "Rescan datasets", args => Path(args, 0, 1)),
        [Key(nameof(ImageMetadataCheckService), nameof(ImageMetadataCheckService.CheckAsync))] =
            new(SystemJobType.Other, "Check image metadata", args => Path(args, 0, 1)),
        [Key(nameof(VideoRescanService), nameof(VideoRescanService.RescanAsync))] =
            new(SystemJobType.Other, "Rescan videos", args => Path(args, 0, 1)),
        [Key(nameof(RemoteImportJob), nameof(RemoteImportJob.RunAsync))] = new(SystemJobType.Other,
            "Import from another Registry", args => args is [RemoteImportRequest request, ..]
                ? Path([request.DestinationOrganization, request.DestinationDataset], 0, 1)
                : null),
        [Key(nameof(HealthCheckJob), nameof(HealthCheckJob.Ping))] = new(SystemJobType.Other, "Health check"),
        [Key(nameof(HangfireUtils), nameof(HangfireUtils.DummyJob))] = new(SystemJobType.Other, "Health check")
    };

    /// <summary>
    /// A run of a recurring job is of the type <see cref="SystemJobType.Recurring"/>, whatever it does, and has the name
    /// of that recurring job; the same job started by hand keeps the name and the type of its work.
    /// </summary>
    public static SystemJobDescription Describe(MonitoredJob job)
    {
        var known = Jobs.GetValueOrDefault(job.Method) ?? new Known(SystemJobType.Other, job.Method);

        return job.RecurringJobId is { } recurring
            ? new SystemJobDescription(SystemJobType.Recurring,
                RecurringJobIds.All.FirstOrDefault(info => info.Id == recurring)?.Name ?? known.Name, recurring)
            : new SystemJobDescription(known.Type, known.Name,
                job.Job is { } loaded ? known.Parameter?.Invoke(loaded.Args) : null);
    }

    /// <summary>
    /// What an administrator may do with a system job in <paramref name="state"/>: a failed job or a waiting retry can
    /// be put back on its queue, and a job that has not run yet, or failed, can be deleted.
    /// </summary>
    public static IReadOnlyList<string> ActionsFor(string state)
    {
        if (state == FailedState.StateName || state == ScheduledState.StateName) return [Requeue, Delete];
        return state == EnqueuedState.StateName ? [Delete] : [];
    }

    private static string Key(string type, string method) => type + "." + method;

    private static string? First(IReadOnlyList<object?> args) => args.Count > 0 ? args[0]?.ToString() : null;

    // "organization/dataset" from two arguments, either of which a job over a wider scope leaves out
    private static string? Path(IReadOnlyList<object?> args, int organization, int dataset)
    {
        var parts = new[] { organization, dataset }
            .Select(i => i < args.Count ? args[i]?.ToString() : null)
            .Where(part => !string.IsNullOrEmpty(part))
            .ToList();
        return parts.Count == 0 ? null : string.Join('/', parts);
    }
}
