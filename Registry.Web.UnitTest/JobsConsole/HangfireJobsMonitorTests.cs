using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using NUnit.Framework;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// <see cref="HangfireJobsMonitor"/> over the InMemory storage, with real jobs in each state. The MySQL storage has its
/// own reads: the integration project runs the same scenarios on it.
/// </summary>
[TestFixture]
public class HangfireJobsMonitorTests
{
    private InMemoryStorage _storage = null!;
    private BackgroundJobClient _client = null!;
    private RecurringJobManager _recurring = null!;
    private HangfireJobsMonitor _monitor = null!;

    [SetUp]
    public void SetUp()
    {
        _storage = new InMemoryStorage();
        var filters = new JobFilterCollection();
        _client = new BackgroundJobClient(_storage, filters);
        _recurring = new RecurringJobManager(_storage, new JobFilterProviderCollection(filters));
        _monitor = new HangfireJobsMonitor(_storage);
    }

    [TearDown]
    public void TearDown() => _storage.Dispose();

    [Test]
    public void TheWaitingAndTheRunningJobs_AreCountedEachWhereTheyAre() =>
        JobsMonitorScenarios.TheWaitingAndTheRunningJobs(_storage, _monitor);

    [Test]
    public void AJob_HasItsHistoryItsFailureAndItsConsoleLines_AndTheStoreSaysHowLongItStays()
    {
        JobsMonitorScenarios.TheJobsThatRan(_storage, _monitor);

        _monitor.Job(Guid.NewGuid().ToString()).ShouldBeNull();
        _monitor.Job("12").ShouldBeNull();
    }

    private static IEnumerable<TestCaseData> Outcomes()
    {
        TestCaseData Row(string name, Action<IBackgroundJobClient, string>? end, RecurringRunOutcome outcome,
            string? error = null) =>
            new TestCaseData(end, outcome, error).SetArgDisplayNames(name);

        yield return Row("queued", (_, _) => { }, RecurringRunOutcome.Queued);
        yield return Row("done", (c, id) => c.ChangeState(id, new SucceededState(null, 0, 1500)),
            RecurringRunOutcome.Done);
        yield return Row("failed", (c, id) => c.ChangeState(id, new FailedState(new TimeoutException("too slow"))),
            RecurringRunOutcome.Failed, "too slow");
        yield return Row("retry scheduled",
            (c, id) => c.ChangeState(id, new ScheduledState(TimeSpan.FromHours(1)) { Reason = "Retry 1: too slow" }),
            RecurringRunOutcome.RetryScheduled, "Retry 1: too slow");
        yield return Row("skipped", (c, id) => c.Delete(id), RecurringRunOutcome.Skipped);
        yield return Row("never", null, RecurringRunOutcome.Never);
    }

    [TestCaseSource(nameof(Outcomes))]
    public void ARecurringJob_TellsHowItsLastRunWent(Action<IBackgroundJobClient, string>? end,
        RecurringRunOutcome outcome, string? error)
    {
        _recurring.AddOrUpdate("nightly", () => MonitoredJobs.Say(null), "0 3 * * *");
        string? run = null;
        if (end != null)
        {
            run = _recurring.TriggerJob("nightly");
            end(_client, run!);
        }

        var facts = _monitor.Recurring(["nightly"]).Single();

        (facts.Cron, facts.LastJobId, facts.Outcome, facts.Error).ShouldBe(("0 3 * * *", run, outcome, error));
        facts.NextRun.ShouldNotBeNull();
        facts.LastRun.HasValue.ShouldBe(end != null);
        facts.Duration.HasValue.ShouldBe(outcome == RecurringRunOutcome.Done);
    }

    [Test]
    public void ARecurringJob_WhoseRunIsGoneOrThatCanNotBeScheduledOrThatDoesNotExist_SaysSo()
    {
        _recurring.AddOrUpdate("expired", () => MonitoredJobs.Say(null), "0 3 * * *");
        _recurring.AddOrUpdate("broken", () => MonitoredJobs.Say(null), "0 3 * * *");
        using (var connection = _storage.GetConnection())
        {
            connection.SetRangeInHash("recurring-job:expired",
                new Dictionary<string, string> { ["LastJobId"] = Guid.NewGuid().ToString() });
            // Due now, with a cron the scheduler can not read
            connection.SetRangeInHash("recurring-job:broken",
                new Dictionary<string, string> { ["Cron"] = "nonsense", ["NextExecution"] = "0" });
            using var transaction = connection.CreateWriteTransaction();
            transaction.AddToSet("recurring-jobs", "broken", 0);
            transaction.Commit();
        }

        using var server = MonitoredJobs.Server(_storage, "box:jobs", 1, "default");
        MonitoredJobs.Until(() => _monitor.Recurring(["broken"])[0].ScheduleError != null, "the scheduler fails");

        var facts = _monitor.Recurring(["expired", "broken", "removed"]);

        facts.Select(f => f.Id).ShouldBe(["expired", "broken", "removed"]);
        facts[0].Outcome.ShouldBe(RecurringRunOutcome.Expired);
        facts[1].ScheduleError.ShouldNotBeNull().ShouldContain("nonsense");
        facts[1].RetryAttempt.ShouldBeGreaterThan(0);
        (facts[2].Cron, facts[2].NextRun, facts[2].Outcome).ShouldBe((null, null, RecurringRunOutcome.Never));
    }
}
