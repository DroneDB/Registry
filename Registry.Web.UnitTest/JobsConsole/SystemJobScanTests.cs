using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Email;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>Which jobs of a state are system jobs, and how the bounded read over them goes on.</summary>
[TestFixture]
public class SystemJobScanTests
{
    private InMemoryStorage _storage = null!;
    private BackgroundJobClient _client = null!;
    private SystemJobScan _scan = null!;

    [SetUp]
    public void SetUp()
    {
        _storage = new InMemoryStorage();
        _client = new BackgroundJobClient(_storage, new JobFilterCollection());
        _scan = new SystemJobScan(new HangfireJobsMonitor(_storage));
    }

    [TearDown]
    public void TearDown() => _storage.Dispose();

    private Task<SystemJobPage> Read(SystemJobFilter filter, int from = 0, params string[] tasks) =>
        _scan.ReadAsync(filter, from,
            (ids, _) => Task.FromResult<IReadOnlySet<string>>(ids.Intersect(tasks).ToHashSet()),
            CancellationToken.None);

    private static IEnumerable<TestCaseData> Jobs()
    {
        TestCaseData Row(string name, Job job, bool hasTask, SystemJobType? listedAs, string? title = null,
            string? parameter = null) =>
            new TestCaseData(job, hasTask, listedAs, title, parameter).SetArgDisplayNames(name);

        static Job Of<T>(Expression<Action<T>> call) => Job.FromExpression(call);
        var dataset = Guid.Parse("11111111-2222-3333-4444-555555555555");

        // A task is one by its type, also when its row was removed
        yield return Row("build with a removed task", Of<DdbJobs>(j => j.Build("org", dataset, "a.tif", false, null)),
            false, null);
        yield return Row("build of an earlier release",
            Of<HangfireUtils>(j => j.BuildWrapper(null!, "a.tif", false, null!)), false, null);
        yield return Row("heavy task",
            Of<HeavyTaskJobWrapper>(j => j.Run("build", "1", "{}", null!, CancellationToken.None)), false, null);
        yield return Row("thumbnail, which was never a task",
            Of<DdbJobs>(j => j.GenerateThumbnail("org", dataset, "a.tif", 100, "x", null)), false,
            SystemJobType.Other, "DdbJobs.GenerateThumbnail");
        yield return Row("e-mail", Of<SendEmailJob>(j => j.SendAsync(
                new EmailMessage(new[] { new EmailAddress("jane@example.com") }, "Hello", "Body"), CancellationToken.None)),
            false, SystemJobType.Email, "Send e-mail", "jane@example.com");
        yield return Row("dataset cleanup",
            Of<DatasetCleanupService>(s => s.CleanupDeletedAsync("org", dataset, null)), false,
            SystemJobType.Cleanup, "Delete the files of a deleted dataset", "org/" + dataset);
        yield return Row("job with a task row", Of<FileJobs>(j => j.Delete("/tmp/a", null)), true, null);
    }

    [TestCaseSource(nameof(Jobs))]
    public async Task AJob_IsListed_WhenNeitherItsTypeNorARowMakesItATask(Job job, bool hasTask,
        SystemJobType? listedAs, string? title, string? parameter)
    {
        var id = _client.Create(job, new EnqueuedState("default"));

        var page = await Read(new SystemJobFilter("Enqueued"), 0, hasTask ? [id] : []);

        page.Items.Select(i => (i.Job.Id, i.Description.Type, i.Description.Name, i.Description.Parameter))
            .ShouldBe(listedAs is { } type ? [(id, type, title!, parameter)] : []);
    }

    [Test]
    public async Task ARunOfARecurringJob_IsOfThatType_WhateverItDoes()
    {
        var recurring = new RecurringJobManager(_storage,
            new JobFilterProviderCollection(new JobFilterCollection()));
        recurring.AddOrUpdate("nightly", "default", () => MonitoredJobs.Say(null), "0 3 * * *",
            new RecurringJobOptions());
        var run = recurring.TriggerJob("nightly")!;
        var byHand = _client.Create<FileJobs>(j => j.Delete("/tmp/a", null), new EnqueuedState("default"));

        var runs = await Read(new SystemJobFilter("Enqueued", SystemJobType.Recurring));
        var cleanups = await Read(new SystemJobFilter("Enqueued", SystemJobType.Cleanup));

        runs.Items.Select(i => (i.Job.Id, i.Description.Parameter)).ShouldBe([(run, "nightly")]);
        cleanups.Items.Select(i => i.Job.Id).ShouldBe([byHand]);
    }

    [Test]
    public async Task ARead_LooksAtABoundedNumberOfJobs_AndOneThatFindsNoneSaysWhereToGoOn()
    {
        // The oldest job is the only system job: every newer one is a task
        var system = _client.Create<FileJobs>(j => j.Delete("/tmp/a", null), new EnqueuedState("default"));
        MonitoredJobs.Tick();
        for (var i = 0; i < IJobsMonitor.MaxJobsPerRead; i++)
            _client.Create<DdbJobs>(j => j.Cleanup("org", Guid.Empty, null), new EnqueuedState("default"));

        var first = await Read(new SystemJobFilter("Enqueued"));
        var rest = await Read(new SystemJobFilter("Enqueued"), first.Next!.Value);

        (first.Items.Count, first.Scanned, first.Next).ShouldBe((0, 500, 500));
        (rest.Items.Single().Job.Id, rest.Next).ShouldBe((system, null));
    }

    [Test]
    public async Task ARead_ContinuesWhereTheLastOneStopped_OverEveryQueue()
    {
        var ids = new List<string>();
        for (var i = 0; i < 130; i++)
        {
            ids.Add(_client.Create<FileJobs>(j => j.Delete("/tmp/a", null),
                new EnqueuedState(i % 2 == 0 ? "default" : "tasks")));
            // A task in between, which takes a place in the read and none in the list
            if (i % 10 == 0)
                _client.Create<DdbJobs>(j => j.Cleanup("org", Guid.NewGuid(), null), new EnqueuedState("default"));
        }

        var read = new List<string>();
        var pages = new List<int>();
        int? from = 0;
        while (from is { } next)
        {
            var page = await Read(new SystemJobFilter("Enqueued"), next);
            read.AddRange(page.Items.Select(i => i.Job.Id));
            pages.Add(page.Items.Count);
            from = page.Next;
        }

        pages.ShouldBe([50, 50, 30]);
        read.ShouldBe(ids, ignoreOrder: true);

        var tasksOnly = await Read(new SystemJobFilter("Enqueued", Queue: "tasks"));
        tasksOnly.Items.Count.ShouldBe(50);
        tasksOnly.Items.ShouldAllBe(i => i.Job.Queue == "tasks");
        (await Read(new SystemJobFilter("Enqueued", SystemJobType.Email))).Items.ShouldBeEmpty();
    }
}
