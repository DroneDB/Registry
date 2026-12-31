using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.Initialization;

/// <summary>
/// IDs of the recurring Hangfire jobs that this application registers itself
/// (<see cref="HangfireJobsInitializer"/>). Housekeeping must never remove them:
/// they are re-created only at the next start.
/// </summary>
public static class RecurringJobIds
{
    public const string CleanupExpiredJobs = "cleanup-expired-jobs";
    public const string SyncJobIndexStates = "sync-jobindex-states";
    public const string RecoverIndexedJobPublications = "recover-indexed-job-publications";
    public const string ProcessPendingBuilds = "process-pending-builds";
    public const string CleanupOrphanedDatasets = "cleanup-orphaned-datasets";
    public const string CleanupOldJobIndices = "cleanup-old-jobindices";
    public const string RecurringDatasetCleanup = "recurring-dataset-cleanup";
    public const string CleanupCache = "cleanup-cache";
    public const string CheckArtifactCompleteness = "check-artifact-completeness";
    public const string IndexReconciliation = "index-reconciliation";
    public const string CheckUpdates = "check-updates";
    public const string RollbackAbandonedShareBatches = "rollback-abandoned-share-batches";
    public const string CleanupTeamRecords = "cleanup-team-records";

    /// <summary>
    /// Every recurring job of the application, with what an administrator reads about it. A new job goes here: without
    /// a name and a description it is not <see cref="Owned"/>.
    /// </summary>
    public static readonly IReadOnlyList<RecurringJobInfo> All =
    [
        new(CleanupExpiredJobs, "Abandoned recurring jobs",
            "Removes the recurring jobs that nothing defines any more",
            nameof(JobScheduleOptions.CleanupExpiredJobsCron), (jobs, _) => jobs.CleanupExpiredJobsCron, Cleanup: true),
        new(SyncJobIndexStates, "Task state sync", "Brings the states of the task history in line with Hangfire",
            nameof(JobScheduleOptions.SyncJobIndexStatesCron), (jobs, _) => jobs.SyncJobIndexStatesCron),
        new(RecoverIndexedJobPublications, "Interrupted task submissions",
            "Publishes or removes the tasks whose submission was interrupted",
            nameof(JobScheduleOptions.RecoverIndexedJobPublicationsCron),
            (jobs, _) => jobs.RecoverIndexedJobPublicationsCron),
        new(ProcessPendingBuilds, "Pending builds", "Queues the builds of the entries that waited for their files",
            nameof(JobScheduleOptions.ProcessPendingBuildsCron), (jobs, _) => jobs.ProcessPendingBuildsCron),
        new(CleanupOrphanedDatasets, "Orphaned dataset folders", "Removes the dataset folders that no dataset uses",
            nameof(JobScheduleOptions.OrphanedDatasetCleanupCron), (jobs, _) => jobs.OrphanedDatasetCleanupCron,
            Cleanup: true),
        new(CleanupOldJobIndices, "Old task history", "Removes the ended tasks older than their retention",
            nameof(JobScheduleOptions.JobIndexCleanupCron), (jobs, _) => jobs.JobIndexCleanupCron, Cleanup: true),
        new(RecurringDatasetCleanup, "Dataset cleanup", "Cleans up the index and the build folders of every dataset",
            nameof(JobScheduleOptions.DatasetCleanupCron), (jobs, _) => jobs.DatasetCleanupCron, Cleanup: true),
        new(CleanupCache, "Cache cleanup", "Removes old files from the cache",
            nameof(JobScheduleOptions.CacheCleanupCron), (jobs, _) => jobs.CacheCleanupCron, Cleanup: true),
        new(CheckArtifactCompleteness, "Build check",
            "Queues the builds of the entries whose built files are missing or outdated",
            nameof(JobScheduleOptions.ArtifactCompletenessCheckerCron),
            (jobs, _) => jobs.ArtifactCompletenessCheckerCron),
        new(IndexReconciliation, "Index reconciliation", "Compares the index of each dataset with its files",
            nameof(JobScheduleOptions.IndexReconciliationCron), (jobs, _) => jobs.IndexReconciliationCron),
        new(CheckUpdates, "Update check", "Asks whether there is a newer Registry",
            nameof(UpdateCheckOptions.UpdateCheckCron), (_, updates) => updates.UpdateCheckCron),
        new(RollbackAbandonedShareBatches, "Abandoned share uploads",
            "Rolls back the share uploads that were left unfinished"),
        new(CleanupTeamRecords, "Old account log",
            $"Removes the records of the account log older than {Teams.TeamCleanupService.ActivityRetentionMonths} months, ended invitations and old custom subdomains",
            Cleanup: true)
    ];

    /// <summary>Every recurring job ID owned by the application (ordinal comparison, as Hangfire stores them).</summary>
    public static readonly FrozenSet<string> Owned = All.Select(job => job.Id).ToFrozenSet();
}

/// <summary>What an administrator reads about a recurring job.</summary>
/// <param name="Id">Its Hangfire id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it does, in one line.</param>
/// <param name="Setting">The setting of its schedule; null when the schedule is fixed.</param>
/// <param name="Schedule">Reads the value of that setting.</param>
/// <param name="Cleanup">Whether it removes what is no longer needed.</param>
public sealed record RecurringJobInfo(
    string Id,
    string Name,
    string Description,
    string? Setting = null,
    Func<JobScheduleOptions, UpdateCheckOptions, string?>? Schedule = null,
    bool Cleanup = false);
