using System.Collections.Generic;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using static Registry.Web.Services.Configuration.ConfigurationFields;
using Default = Registry.Web.Models.Configuration.JobScheduleOptions.DefaultCrons;

namespace Registry.Web.Services.Configuration;

/// <summary>The admin configuration sections of the recurring jobs and the job retention.</summary>
public sealed class JobScheduleSections : IConfigurationSectionBuilder
{
    private readonly ConfigurationView _view;

    public JobScheduleSections(ConfigurationView view)
    {
        _view = view;
    }

    public IEnumerable<PlacedSection> Build() =>
    [
        new(ConfigurationSection.CronJobs, BuildCronJobsSection())
    ];

    /// <summary>An age of the cache cleanup: whole days, in the range libddb accepts.</summary>
    private static ConfigurationFieldDataDto CacheAgeField(string key, string displayName, string description,
        int currentValue, int defaultValue) =>
        NumberField(key, displayName, $"{description} 0 removes them at every run.", currentValue, defaultValue,
            minValue: 0, maxValue: CacheCleanupOptions.MaxDays, unit: "days");

    private ConfigurationSectionDataDto BuildCronJobsSection()
    {
        var jobs = _view.Configured<JobScheduleOptions>();
        var jobsDefault = _view.Shipped<JobScheduleOptions>();
        // A cron the file leaves empty runs its job's default (JobScheduleOptions.DefaultCrons: the shipped files leave it unset),
        // so that is the default the page shows and the one an empty field means (FR-ADM-13)
        return Section("CronJobs", "Cron Jobs",
            "Recurring background job schedules (cron expressions) and retention periods.",
            [
                StringField("CleanupExpiredJobsCron", "Cleanup Expired Jobs Cron",
                    $"Cron expression for removing abandoned recurring jobs: created more than 30 days ago, with a failed last run. The jobs of Registry itself are never removed. Default: '{Default.CleanupExpiredJobsCron}' (daily at midnight). Set to 'disabled' to remove.",
                    jobs.CleanupExpiredJobsCron, Default.CleanupExpiredJobsCron, "cron"),

                StringField("SyncJobIndexStatesCron", "Sync Job Index States Cron",
                    $"Cron expression for reconciling JobIndex states across restarts. Default: '{Default.SyncJobIndexStatesCron}' (hourly).",
                    jobs.SyncJobIndexStatesCron, Default.SyncJobIndexStatesCron, "cron"),

                StringField("RecoverIndexedJobPublicationsCron", "Recover Indexed Job Publications Cron",
                    $"Cron expression for completing indexed job publications interrupted before the job became runnable. Default: '{Default.RecoverIndexedJobPublicationsCron}' (every minute).",
                    jobs.RecoverIndexedJobPublicationsCron, Default.RecoverIndexedJobPublicationsCron, "cron"),

                StringField("ProcessPendingBuildsCron", "Process Pending Builds Cron",
                    $"Cron expression for retrying pending builds. Default: '{Default.ProcessPendingBuildsCron}' (every 6 hours).",
                    jobs.ProcessPendingBuildsCron, Default.ProcessPendingBuildsCron, "cron"),

                StringField("OrphanedDatasetCleanupCron", "Orphaned Dataset Cleanup Cron",
                    $"Cron expression for cleaning up orphaned dataset folders. Default: '{Default.OrphanedDatasetCleanupCron}' (daily at 3 AM).",
                    jobs.OrphanedDatasetCleanupCron, Default.OrphanedDatasetCleanupCron, "cron"),

                StringField("DatasetCleanupCron", "Dataset Cleanup Cron",
                    $"Cron expression for full DDB cleanup (entries + build artifacts) on all datasets. Default: '{Default.DatasetCleanupCron}' (daily at midnight).",
                    jobs.DatasetCleanupCron, Default.DatasetCleanupCron, "cron"),

                StringField("ArtifactCompletenessCheckerCron", "Artifact Completeness Checker Cron",
                    $"Cron expression for scanning entries and rebuilding incomplete artifacts. Default: '{Default.ArtifactCompletenessCheckerCron}' (daily at 2 AM).",
                    jobs.ArtifactCompletenessCheckerCron, Default.ArtifactCompletenessCheckerCron, "cron"),

                StringField("JobIndexCleanupCron", "Job Index Cleanup Cron",
                    $"Cron expression for purging old terminal JobIndex records. Default: '{Default.JobIndexCleanupCron}' (daily at 4 AM).",
                    jobs.JobIndexCleanupCron, Default.JobIndexCleanupCron, "cron"),

                StringField("CacheCleanupCron", "Cache Cleanup Cron",
                    $"Cron expression for removing old libddb cache entries (rendered tiles, downloaded rasters, DSM tiles, leftover temporary folders). Default: '{Default.CacheCleanupCron}' (daily at 4:30 AM).",
                    jobs.CacheCleanupCron, Default.CacheCleanupCron, "cron"),

                CacheAgeField("CacheCleanupTileDays", "Cache Cleanup: Tiles (days)",
                    "Days after their last change the folders of rendered map tiles are removed.",
                    jobs.CacheCleanupTileDays, jobsDefault.CacheCleanupTileDays),

                CacheAgeField("CacheCleanupDownloadDays", "Cache Cleanup: Downloads (days)",
                    "Days after their last change the copies of remote rasters downloaded for map tiles are removed.",
                    jobs.CacheCleanupDownloadDays, jobsDefault.CacheCleanupDownloadDays),

                CacheAgeField("CacheCleanupDsmDays", "Cache Cleanup: DSM Tiles (days)",
                    "Days after their last change the elevation tiles of the DSM service are removed.",
                    jobs.CacheCleanupDsmDays, jobsDefault.CacheCleanupDsmDays),

                CacheAgeField("CacheCleanupTempDays", "Cache Cleanup: Temporary Folders (days)",
                    "Days after their last change the folders that crashed or interrupted libddb requests left are removed.",
                    jobs.CacheCleanupTempDays, jobsDefault.CacheCleanupTempDays),

                NumberField("JobIndexRetentionDays", "Job Index Retention (days)",
                    "Number of days to keep terminal (Succeeded/Failed/Deleted) JobIndex records.",
                    jobs.JobIndexRetentionDays, jobsDefault.JobIndexRetentionDays,
                    minValue: 1, unit: "days"),

                NumberField("HangfireJobRetentionDays", "Hangfire Job Retention (days)",
                    "Expiration timeout for succeeded Hangfire jobs. Failed jobs are kept for diagnostics. Minimum: 1 day.",
                    jobs.HangfireJobRetentionDays, jobsDefault.HangfireJobRetentionDays,
                    minValue: 1, unit: "days"),

                NumberField("HangfireInvisibilityTimeoutHours", "Hangfire Invisibility Timeout (hours)",
                    "MySQL storage: hours before a running job is considered abandoned and eligible for re-dequeue. Raise for long-running builds. Minimum: 1 hour.",
                    jobs.HangfireInvisibilityTimeoutHours, jobsDefault.HangfireInvisibilityTimeoutHours,
                    minValue: 1, unit: "hours")
            ]);
    }
}
