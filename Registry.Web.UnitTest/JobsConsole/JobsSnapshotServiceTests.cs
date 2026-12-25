using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.Server;
using Hangfire.States;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// <see cref="JobsSnapshotService"/> over the InMemory job storage with real jobs in each state and the job index on
/// SQLite.
/// </summary>
[TestFixture]
public sealed class JobsSnapshotServiceTests
{
    // Keeps a heavy-tool job running without running its tool
    private sealed class HoldHeavyTasks(string gate) : IServerFilter
    {
        public void OnPerforming(PerformingContext context)
        {
            if (context.BackgroundJob.Job.Type != typeof(HeavyTaskJobWrapper)) return;

            MonitoredJobs.Hold(gate);
            context.Canceled = true;
        }

        public void OnPerformed(PerformedContext context)
        {
        }
    }

    private static Func<Task<JobsSnapshotDto>> Reader(IJobsMonitor monitor, TestDb<RegistryContext> db,
        RegistryContext context, TimeProvider time) =>
        JobsSnapshotScenarios.Reader(monitor, new JobIndexQuery(context),
            services => services.AddSingleton(db.Options).AddScoped(_ => db.NewContext())
                .AddScoped<IJobIndexQuery, JobIndexQuery>(), time);

    [Test]
    public async Task EveryJobIsCountedAndListedWhereItIs()
    {
        using var storage = new InMemoryStorage();
        using var db = TestDb.Create<RegistryContext>();
        var filters = new JobFilterCollection();
        var client = new BackgroundJobClient(storage, filters);
        var recurring = new RecurringJobManager(storage, new JobFilterProviderCollection(filters));
        var gate = MonitoredJobs.NewGate();
        var now = DateTime.UtcNow;

        var rows = new List<JobIndex>();
        JobIndex Row(string id, string state, string tool = "zip", double secondsInState = 0, string? user = "u1")
        {
            var row = new JobIndex
            {
                JobId = id, OrgSlug = "org", DsSlug = "ds", ToolId = tool, ToolVersion = "1", CurrentState = state,
                UserId = user, Path = "a.tif", CreatedAtUtc = now.AddDays(-1),
                LastStateChangeUtc = now.AddSeconds(-secondsInState)
            };
            rows.Add(row);
            return row;
        }

        using var server = new BackgroundJobServer(new BackgroundJobServerOptions
        {
            ServerName = "box:jobs", WorkerCount = 4, Queues = ["default"], Activator = new JobActivator(),
            SchedulePollingInterval = TimeSpan.FromMilliseconds(100),
            FilterProvider = new JobFilterProviderCollection(Held(gate), new JobFilterAttributeFilterProvider())
        }, storage);
        try
        {
            string Started(Func<string> submit)
            {
                var id = submit();
                MonitoredJobs.Reaches(storage, id, ProcessingState.StateName);
                return id;
            }

            recurring.AddOrUpdate("held", () => MonitoredJobs.Hold(gate), "0 0 1 1 *");
            var system = Started(() => recurring.TriggerJob("held")!);
            MonitoredJobs.Tick();
            var task = Started(() => client.Enqueue(() => MonitoredJobs.Hold(gate)));
            (Row(task, "Processing").ProgressPercent, rows[^1].TargetLabel) = (40, "3 images");
            MonitoredJobs.Tick();
            var withoutRow = Started(() => client.Create(Job.FromExpression<HeavyTaskJobWrapper>(
                w => w.Run("zip", "1", "{}", null!, CancellationToken.None)), new EnqueuedState()));

            Row(client.Create(() => MonitoredJobs.Say(null), new EnqueuedState("builds")), "Enqueued");
            client.Create(() => MonitoredJobs.Say(null), new EnqueuedState("builds"));
            Row(client.Create(() => MonitoredJobs.Say(null), new WaitingState()), "Waiting", secondsInState: 120);
            Row(client.Create(() => MonitoredJobs.Say(null), new RawIndexingState([])), "Indexing",
                secondsInState: 5);
            Row(client.Schedule(() => MonitoredJobs.Say(null), TimeSpan.FromDays(1)), "Scheduled");
            // A task of an earlier hour, and one of each end within it
            Row("old", "Succeeded").SucceededAtUtc = now.AddHours(-2);
            Row("done", "Succeeded").SucceededAtUtc = now.AddMinutes(-10);
            Row("broken", "Failed").FailedAtUtc = now.AddMinutes(-20);

            await using var context = db.NewContext();
            context.JobIndices.AddRange(rows);
            context.JobHostHeartbeats.Add(new JobHostHeartbeat
            {
                Machine = "gone", Role = "ProcessingNode", Version = "1", DisksJson = "[]",
                UpdatedAtUtc = now.AddMinutes(-10)
            });
            await context.SaveChangesAsync();

            var monitor = new HangfireJobsMonitor(storage);
            var picture = await Reader(monitor, db, context, TimeProvider.System)();

            var counts = picture.Counts;
            (counts.BusyWorkers, counts.TotalWorkers, counts.Enqueued, counts.WaitingForSlot, counts.WaitingForNode,
                counts.Scheduled, counts.Indexing, counts.SucceededLastHour, counts.FailedLastHour)
                .ShouldBe((3, 4, 2, 1, 0, 1, 1, 1, 1));

            var queues = picture.Queues.ToDictionary(q => q.Name);
            picture.Queues.Select(q => q.Name).ShouldBe(["builds", "rebuilds", "tasks", "default"]);
            (queues["builds"].Enqueued, queues["builds"].TotalWorkers).ShouldBe((2, 0));
            (queues["default"].BusyWorkers, queues["default"].TotalWorkers, queues["default"].LatencySeconds)
                .ShouldBe((3, 4, null));
            // Neither a running nor a waiting task is in the latency of a queue
            picture.OldestWait!.Queue.ShouldBe("builds");

            var lines = picture.WaitingLines.ToDictionary(l => l.Kind);
            lines["slot"].OldestSeconds!.Value.ShouldBeInRange(120, 150);
            (lines["node"].Count, lines["scheduled"].Count, lines["indexing"].Count).ShouldBe((0, 1, 1));

            picture.Servers.ShouldHaveSingleItem().Running.ShouldBe([system, task, withoutRow], ignoreOrder: true);
            picture.RunningTotal.ShouldBe(3);
            picture.Running.Select(r => (r.JobId, r.Kind, r.ToolId, r.RecurringJobId)).ShouldBe(
            [
                (system, "system", null, "held"),
                (task, "task", "zip", null),
                // A heavy-tool job without a row is a task all the same
                (withoutRow, "task", null, null)
            ]);
            var listed = picture.Running[1];
            (listed.Name, listed.Target, listed.ProgressPercent, listed.DsSlug).ShouldBe(("zip", "3 images", 40, "ds"));
            picture.Problems.Where(p => p.Rule == JobHealthRules.QueueWithoutServer).Select(p => p.Subject)
                .ShouldBe(["builds", "rebuilds", "tasks"]);
            picture.Problems.Where(p => p.Rule == JobHealthRules.HostLost).Select(p => p.Subject).ShouldBe(["gone"]);
        }
        finally
        {
            MonitoredJobs.Open(gate);
        }
    }

    private static JobFilterCollection Held(string gate)
    {
        var filters = new JobFilterCollection();
        filters.Add(new HoldHeavyTasks(gate));
        return filters;
    }

    private static readonly DateTime Now = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);

    // A job storage that runs these jobs on one server, each since the start it knows
    private static Mock<IJobsMonitor> Processing(IEnumerable<(string Id, DateTime Start)> jobs)
    {
        var monitor = new Mock<IJobsMonitor>();
        monitor.Setup(m => m.Servers()).Returns([new JobServerFacts("box:jobs:1", "box", "jobs", ["default"], 60, Now, Now)]);
        monitor.Setup(m => m.Processing()).Returns(jobs
            .Select(job => new MonitoredJob(job.Id, null, "Some.Job", ProcessingState.StateName, Now, null, "default",
                null, "box:jobs:1", job.Start, null, null))
            .ToList());
        monitor.Setup(m => m.Queues()).Returns([]);
        return monitor;
    }

    [TestCase(14, 0.1, false, TestName = "ATask_ThatWaitedForItsNodeAndNowRuns")]
    [TestCase(0.1, 14, true, TestName = "ATask_WhoseLostRunWasReplaced")]
    public async Task ATask_RunsSinceTheStartOfItsRow(double hoursInStorage, double hoursInRow, bool longRunning)
    {
        var monitor = Processing([("task", Now.AddHours(-hoursInStorage)), ("system", Now.AddHours(-1))]);
        monitor.Setup(m => m.Recurring(It.IsAny<IReadOnlyCollection<string>>())).Returns([]);
        monitor.Setup(m => m.IdHeadroom()).Returns([]);
        using var db = TestDb.Create<RegistryContext>();
        await using var context = db.NewContext();
        context.JobIndices.Add(new JobIndex
        {
            JobId = "task", OrgSlug = "org", DsSlug = "ds", ToolId = "zip", ToolVersion = "1",
            CurrentState = "Processing", CreatedAtUtc = Now.AddDays(-1), ProcessingAtUtc = Now.AddHours(-hoursInRow)
        });
        await context.SaveChangesAsync();

        var picture = await Reader(monitor.Object, db, context, new FakeTime(Now))();

        string[] longestFirst = longRunning ? ["task", "system"] : ["system", "task"];
        picture.Running.Select(job => job.JobId).ShouldBe(longestFirst);
        picture.Servers.ShouldHaveSingleItem().Running.ShouldBe(longestFirst);
        var task = picture.Running.Single(job => job.JobId == "task");
        (task.StartedAt, task.LongRunning).ShouldBe((Now.AddHours(-hoursInRow), longRunning));
    }

    [Test]
    public async Task ThePicture_DoesNotWaitForTheUsualRunTimes_AndTakesThemOnceRead()
    {
        var release = new TaskCompletionSource<SucceededRun[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var index = new Mock<IJobIndexQuery>();
        index.Setup(i => i.GetSucceededRunsAsync(It.IsAny<TimeWindow>(), It.IsAny<CancellationToken>()))
            .Returns(release.Task);
        var time = new FakeTime(Now);
        var monitor = Processing([]);
        using var db = TestDb.Create<RegistryContext>();
        using var services = new ServiceCollection().AddSingleton(db.Options).AddScoped(_ => db.NewContext())
            .BuildServiceProvider();
        using var metrics = JobMetricsScenarios.Service(s => s.AddScoped(_ => index.Object), time);
        var inputs = new JobHealthInputs(monitor.Object, JobsSnapshotScenarios.Recurring(monitor.Object),
            Microsoft.Extensions.Options.Options.Create(new Models.Configuration.StorageOptions()), metrics,
            new JobHostHeartbeats(services.GetRequiredService<IServiceScopeFactory>(), time), time,
            NullLogger<JobHealthInputs>.Instance);

        await inputs.RefreshAsync();
        await inputs.RefreshAsync();
        (await inputs.CurrentAsync()).RunP95.ShouldBeEmpty();

        release.SetResult([.. Enumerable.Repeat(new SucceededRun("zip", Now.AddSeconds(-7), Now), 20)]);
        MonitoredJobs.Until(() =>
        {
            inputs.RefreshAsync().GetAwaiter().GetResult();
            return inputs.CurrentAsync().GetAwaiter().GetResult().RunP95.Count > 0;
        }, "a refresh after the read takes its value");
        (await inputs.CurrentAsync()).RunP95["zip"].ShouldBe(7);
        index.Invocations.Count.ShouldBe(1);
    }

    [Test]
    public async Task TheRulesSeeEveryRunningJob_ThoughTheLongestFiftyAreListed_AndAnInputThatFailsHidesNothing()
    {
        var monitor = Processing(Enumerable.Range(1, 55).Select(i =>
            (i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), Now.AddHours(-13).AddMinutes(-i))));
        monitor.Setup(m => m.Recurring(It.IsAny<IReadOnlyCollection<string>>())).Throws<TimeoutException>();
        monitor.SetupSequence(m => m.IdHeadroom()).Returns([new TableIdHeadroom("State", 95, 100)])
            .Throws<TimeoutException>();
        using var db = TestDb.Create<RegistryContext>();
        await using var context = db.NewContext();
        var time = new FakeTime(Now);
        var read = Reader(monitor.Object, db, context, time);

        var picture = await read();

        (picture.RunningTotal, picture.Running.Count).ShouldBe((55, 50));
        picture.Running[0].JobId.ShouldBe("55");
        picture.Running.ShouldAllBe(job => job.LongRunning);
        picture.Problems.Count(p => p.Rule == JobHealthRules.LongRun).ShouldBe(55);

        // An input that was read once keeps its values when a later read fails
        time.Advance(TimeSpan.FromHours(1));
        var later = await read();
        monitor.Verify(m => m.IdHeadroom(), Times.Exactly(2));
        foreach (var problems in new[] { picture.Problems, later.Problems })
            problems.Where(p => p.Rule == JobHealthRules.IdHeadroom).ShouldHaveSingleItem().Subject.ShouldBe("State");
    }
}
