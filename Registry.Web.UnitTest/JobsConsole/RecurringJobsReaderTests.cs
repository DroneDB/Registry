using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary><see cref="RecurringJobsReader"/>: one row per state a recurring job can be in.</summary>
[TestFixture]
public sealed class RecurringJobsReaderTests
{
    [Test]
    public void EachRecurringJob_SaysWhetherItIsScheduledAndHowItsLastRunWent()
    {
        using var storage = new InMemoryStorage();
        var filters = new JobFilterCollection();
        var client = new BackgroundJobClient(storage, filters);
        var recurring = new RecurringJobManager(storage, new JobFilterProviderCollection(filters));
        var gate = MonitoredJobs.NewGate();

        // A job of the queue "builds" stays queued: the server takes "default" only
        void Define(string id, string queue = "default") =>
            recurring.AddOrUpdate(id, queue, () => MonitoredJobs.Hold(gate), "0 0 1 1 *", new RecurringJobOptions());

        string Run(string id, Action<string>? end = null)
        {
            Define(id, "builds");
            var run = recurring.TriggerJob(id)!;
            end?.Invoke(run);
            return run;
        }

        void Store(string id, params (string Field, string Value)[] fields)
        {
            using var connection = storage.GetConnection();
            connection.SetRangeInHash("recurring-job:" + id, fields.ToDictionary(f => f.Field, f => f.Value));
        }

        using var server = MonitoredJobs.Server(storage, "box:jobs", 1, "default");
        try
        {
            Run(RecurringJobIds.SyncJobIndexStates);
            Run(RecurringJobIds.ProcessPendingBuilds, run => client.ChangeState(run, new SucceededState(null, 0, 1500)));
            Run(RecurringJobIds.CleanupOrphanedDatasets,
                run => client.ChangeState(run, new FailedState(new InvalidOperationException("Cannot open /srv/data/x"))));
            Run(RecurringJobIds.CleanupOldJobIndices,
                run => client.ChangeState(run, new ScheduledState(TimeSpan.FromHours(1))));
            Define(RecurringJobIds.CleanupCache);
            Store(RecurringJobIds.CleanupCache, ("LastJobId", Guid.NewGuid().ToString()));
            Define(RecurringJobIds.IndexReconciliation);
            Store(RecurringJobIds.IndexReconciliation, ("Error", "no such time zone"));
            Define(RecurringJobIds.CheckUpdates);

            // An earlier run is in progress when the next one is skipped
            Define(RecurringJobIds.RecurringDatasetCleanup);
            var earlier = recurring.TriggerJob(RecurringJobIds.RecurringDatasetCleanup)!;
            MonitoredJobs.Reaches(storage, earlier, ProcessingState.StateName);
            var skipped = recurring.TriggerJob(RecurringJobIds.RecurringDatasetCleanup)!;
            client.Delete(skipped);
            Define(RecurringJobIds.CheckArtifactCompleteness);
            Store(RecurringJobIds.CheckArtifactCompleteness, ("LastJobId", earlier));

            var monitor = new HangfireJobsMonitor(storage);
            var jobs = JobsSnapshotScenarios
                .Recurring(monitor, new JobScheduleOptions { CleanupExpiredJobsCron = "disabled" })
                .Read();

            jobs.Select(j => j.Id).ShouldBe(RecurringJobIds.All.Select(j => j.Id));
            var rows = jobs.ToDictionary(j => j.Id, j => (j.Status, j.Outcome));
            rows.ShouldBe(new Dictionary<string, (string, string)>
            {
                [RecurringJobIds.CleanupExpiredJobs] = ("disabled", "never"),
                [RecurringJobIds.SyncJobIndexStates] = ("enabled", "queued"),
                [RecurringJobIds.ProcessPendingBuilds] = ("enabled", "done"),
                [RecurringJobIds.CleanupOrphanedDatasets] = ("enabled", "failed"),
                [RecurringJobIds.CleanupOldJobIndices] = ("enabled", "retry-scheduled"),
                [RecurringJobIds.CleanupCache] = ("enabled", "expired"),
                [RecurringJobIds.IndexReconciliation] = ("not-scheduled", "never"),
                [RecurringJobIds.CheckUpdates] = ("enabled", "never"),
                [RecurringJobIds.RecurringDatasetCleanup] = ("enabled", "skipped"),
                [RecurringJobIds.CheckArtifactCompleteness] = ("enabled", "running"),
                // None of these is in the storage, and none is switched off
                [RecurringJobIds.RecoverIndexedJobPublications] = ("not-scheduled", "never"),
                [RecurringJobIds.RollbackAbandonedShareBatches] = ("not-scheduled", "never"),
                [RecurringJobIds.CleanupTeamRecords] = ("not-scheduled", "never")
            }, ignoreOrder: true);

            var done = jobs.Single(j => j.Id == RecurringJobIds.ProcessPendingBuilds);
            (done.DurationSeconds, done.Cron, done.Setting).ShouldBe((1.5, "0 0 1 1 *", "ProcessPendingBuildsCron"));
            // No server path in what failed
            jobs.Single(j => j.Id == RecurringJobIds.CleanupOrphanedDatasets).Error
                .ShouldBe("Cannot open [server path]");

            // The earlier run is shown as running by the live picture, under its recurring job
            monitor.Processing().ShouldHaveSingleItem().RecurringJobId.ShouldBe(RecurringJobIds.RecurringDatasetCleanup);
        }
        finally
        {
            MonitoredJobs.Open(gate);
        }
    }
}
