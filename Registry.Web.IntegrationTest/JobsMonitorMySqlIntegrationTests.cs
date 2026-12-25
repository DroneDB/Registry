using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.MySql;
using Hangfire.States;
using NUnit.Framework;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The reads of <see cref="HangfireJobsMonitor"/> on the MySQL job storage (MariaDB), which has its own statements: the
/// scenarios the unit project runs on the InMemory storage, and what only this storage has.
/// </summary>
[TestFixture]
public class JobsMonitorMySqlIntegrationTests : HangfireMySqlTestBase
{
    private (MySqlStorage Storage, HangfireJobsMonitor Monitor) Monitored()
    {
        var storage = Storage();
        return (storage, new HangfireJobsMonitor(storage, Configuration(), TablesPrefix));
    }

    private Task Sql(string sql) => MariaDbServer.ExecuteAsync(Connection, sql);

    [Test]
    public void TheWaitingAndTheRunningJobs_AreCountedEachWhereTheyAre()
    {
        var (storage, monitor) = Monitored();

        JobsMonitorScenarios.TheWaitingAndTheRunningJobs(storage, monitor, id =>
            Sql($"UPDATE `{TablesPrefix}Job` SET CreatedAt = CreatedAt - INTERVAL 3 DAY WHERE Id = {long.Parse(id, CultureInfo.InvariantCulture)}")
                .GetAwaiter().GetResult());

        // The deleted job kept its queue entry, which the monitoring API counts
        storage.GetMonitoringApi().EnqueuedCount("builds").ShouldBe(3);
        monitor.StateCounts().Keys.ShouldContain("Waiting");
        monitor.StateCounts("Indexing").ShouldBe(new Dictionary<string, long> { ["Indexing"] = 1 });
    }

    [Test]
    public void TheJobsThatRan_AreReadWithTheirDetails()
    {
        var (storage, monitor) = Monitored();

        JobsMonitorScenarios.TheJobsThatRan(storage, monitor);

        monitor.Job("999999").ShouldBeNull();
        // MySQL would read this text as the number of an existing job
        monitor.Job("1x").ShouldBeNull();
        monitor.JobsInState("Failed", 1, 10).ShouldBeEmpty();
    }

    [Test]
    public void TheRecurringJobs_AreReadFromTheirStoredFields()
    {
        var (storage, monitor) = Monitored();
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        var recurring = new RecurringJobManager(storage, new JobFilterProviderCollection(new JobFilterCollection()));
        foreach (var id in new[] { "done", "failed", "expired", "broken" })
            recurring.AddOrUpdate(id, () => MonitoredJobs.Say(null), "0 3 * * *");
        var done = recurring.TriggerJob("done")!;
        client.ChangeState(done, new SucceededState(null, 0, 1500));
        client.ChangeState(recurring.TriggerJob("failed")!, new FailedState(new TimeoutException("too slow")));
        using (var connection = storage.GetConnection())
        {
            connection.SetRangeInHash("recurring-job:expired",
                new Dictionary<string, string> { ["LastJobId"] = "999999" });
            connection.SetRangeInHash("recurring-job:broken",
                new Dictionary<string, string> { ["Error"] = "no such time zone", ["RetryAttempt"] = "5" });
        }

        var facts = monitor.Recurring(["done", "failed", "expired", "broken", "removed"]);

        facts.Select(f => f.Outcome).ShouldBe([
            RecurringRunOutcome.Done, RecurringRunOutcome.Failed, RecurringRunOutcome.Expired,
            RecurringRunOutcome.Never, RecurringRunOutcome.Never
        ]);
        (facts[0].LastJobId, facts[0].Duration, facts[0].Cron)
            .ShouldBe((done, TimeSpan.FromMilliseconds(1500), "0 3 * * *"));
        facts[0].NextRun.ShouldNotBeNull().Kind.ShouldBe(DateTimeKind.Utc);
        facts[0].LastRun.ShouldNotBeNull().ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        facts[1].Error.ShouldBe("too slow");
        (facts[3].ScheduleError, facts[3].RetryAttempt).ShouldBe(("no such time zone", 5));
        facts[4].Cron.ShouldBeNull();
    }

    [Test]
    public async Task TheIdHeadroom_IsTheNextIdOfEachTableAgainstTheLargestItsColumnHolds()
    {
        var (storage, monitor) = Monitored();
        var sets = $"{TablesPrefix}Set";
        var counters = $"{TablesPrefix}Counter";
        await Sql($"ALTER TABLE `{sets}` MODIFY Id BIGINT NOT NULL AUTO_INCREMENT, AUTO_INCREMENT = 5000000000");
        await Sql($"ALTER TABLE `{counters}` MODIFY Id INT UNSIGNED NOT NULL AUTO_INCREMENT");

        TableIdHeadroom Table(string name) => monitor.IdHeadroom().Single(t => t.Table == name);

        (Table(sets).NextId, Table(sets).MaxId).ShouldBe((5000000000UL, (ulong)long.MaxValue));
        Table(counters).MaxId.ShouldBe(uint.MaxValue);
        var jobs = Table($"{TablesPrefix}Job");
        jobs.MaxId.ShouldBe((ulong)int.MaxValue);

        // The value is the current one, not one of cached statistics
        new BackgroundJobClient(storage, new JobFilterCollection()).Create(() => MonitoredJobs.Say(null),
            new EnqueuedState("builds"));
        Table($"{TablesPrefix}Job").NextId.ShouldBeGreaterThan(jobs.NextId);
        monitor.IdHeadroom().ShouldAllBe(t => t.Table.StartsWith(TablesPrefix));
    }
}
