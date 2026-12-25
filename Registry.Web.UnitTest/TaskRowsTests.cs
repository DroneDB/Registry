using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using Registry.Web.Models;
using Registry.Web.Models.DTO;

namespace Registry.Web.Test;

/// <summary>
/// U-302, the task rows (FR-XC-15, D-024, D-037, D-038): the actions a task summary offers its reader
/// (<see cref="TaskActions"/>, FR-PRC-21), the label of its target (FR-PRC-22, FR-PRC-43), the wait on a processing
/// node and its state filter (FR-PRC-37), the user who cancelled it (FR-PRC-20) and the queued state of a retry at
/// once (FR-PRC-19).
/// </summary>
[TestFixture]
public class TaskRowsTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    private RegistryContext _db = null!;

    [SetUp]
    public void SetUp() => _db = TestDb.CreateContext<RegistryContext>();

    [TearDown]
    public void TearDown() => _db.Dispose();

    private JobIndex Add(string id, string state, string? userId = null, Action<JobIndex>? set = null)
    {
        var row = new JobIndex
        {
            JobId = id, OrgSlug = Org, DsSlug = Ds, ToolId = "merge-multispectral", ToolVersion = "1",
            CurrentState = state, UserId = userId, CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow
        };
        set?.Invoke(row);
        _db.JobIndices.Add(row);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        return row;
    }

    private JobIndex Row(string id) => _db.JobIndices.AsNoTracking().Single(x => x.JobId == id);

    private JobIndexWriter Writer() => new(_db, NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>());

    // ---- The actions of a row (D-024, D-033, D-037) ----

    [TestCase("Processing", true, true, new[] { "viewLog", "cancel" })]
    [TestCase("Enqueued", true, true, new[] { "viewLog", "cancel" })]
    [TestCase("Failed", true, true, new[] { "viewLog", "retry", "delete" })]
    [TestCase("Succeeded", true, true, new[] { "viewLog", "delete" })]
    [TestCase("Deleted", true, true, new[] { "viewLog", "delete" })]
    [TestCase("Processing", true, false, new[] { "viewLog" })]
    [TestCase("Failed", true, false, new[] { "viewLog" })]
    [TestCase("Processing", false, true, new string[0])]
    [TestCase("Failed", false, false, new string[0])]
    public void Actions_FollowTheStateAndTheCallersRights(string state, bool mayTouch, bool canWrite, string[] expected) =>
        TaskActions.For(state, mayTouch, canWrite).ShouldBe(expected);

    // A task that committed its result: its cancel answers 400 (D-002) and its retry 409 (D-037), so neither is offered
    [TestCase("Processing", new[] { "viewLog" })]
    [TestCase("Failed", new[] { "viewLog", "delete" })]
    [TestCase("Succeeded", new[] { "viewLog", "delete" })]
    public void ACommittedTask_OffersNeitherCancelNorRetry(string state, string[] expected) =>
        TaskActions.For(state, mayTouch: true, canWrite: true, committed: true).ShouldBe(expected);

    [Test]
    public void TheCaller_TouchesItsOwnTasks_SystemTasks_AndEveryTaskOfADatasetItOwns()
    {
        var member = new TaskCaller("u1", OwnsDataset: false, CanWrite: true);
        member.MayTouch("u1").ShouldBeTrue();
        member.MayTouch(null).ShouldBeTrue("a system task");
        member.MayTouch("u2").ShouldBeFalse();
        new TaskCaller("u1", OwnsDataset: true, CanWrite: true).MayTouch("u2").ShouldBeTrue();
        new TaskCaller(null, OwnsDataset: false, CanWrite: false).MayTouch("u2").ShouldBeFalse();
    }

    // NFR-001, FR-XC-15: a reader cancels the active task it started of a tool that needs only read access, and only that
    [TestCase("Processing", false, new[] { "viewLog", "cancel" })]
    [TestCase("Enqueued", false, new[] { "viewLog", "cancel" })]
    [TestCase("Processing", true, new[] { "viewLog" })]
    [TestCase("Failed", false, new[] { "viewLog" })]
    [TestCase("Deleted", false, new[] { "viewLog" })]
    public void AReader_CancelsItsOwnActiveTaskOfAReadTool(string state, bool committed, string[] expected) =>
        TaskActions.For(state, mayTouch: true, canWrite: false, committed, ownReadTask: true).ShouldBe(expected);

    [Test]
    public void AReadTask_IsTheCallersOwn_OnlyForTheUserWhoStartedIt_AndForAReadTool()
    {
        var reader = new TaskCaller("u1", OwnsDataset: false, CanWrite: false,
            ReadTools: new System.Collections.Generic.HashSet<string> { "raster-contours", "raster-export" });

        reader.ActionsOn("Processing", "u1", toolId: "raster-contours").ShouldBe(["viewLog", "cancel"]);
        reader.ActionsOn("Processing", "u1", toolId: "raster-export").ShouldBe(["viewLog", "cancel"]);
        reader.ActionsOn("Processing", "u1", toolId: "merge-multispectral").ShouldBe(["viewLog"], "a write tool");
        reader.ActionsOn("Processing", "u2", toolId: "raster-contours").ShouldBeEmpty("the task of another reader");
        reader.ActionsOn("Processing", null, toolId: "raster-contours").ShouldBe(["viewLog"], "a task of no user");
        new TaskCaller(null, OwnsDataset: false, CanWrite: false, reader.ReadTools)
            .OwnsReadTask(null, "raster-contours").ShouldBeFalse("an anonymous caller owns no task");
        // A writer keeps every right of a writer
        new TaskCaller("u1", OwnsDataset: false, CanWrite: true, reader.ReadTools)
            .ActionsOn("Failed", "u1", toolId: "raster-contours").ShouldBe(["viewLog", "retry", "delete"]);
    }

    // ---- The task list ----

    // The canonical page is cached, for every reader of the dataset (the actions are the caller's all the same), and
    // computed by the history of the cache's own scope: here the same one
    private TaskHistory History(User? user, bool ownsDataset, bool canWrite, TaskUserNames? names = null,
        ILiveJobServers? servers = null)
    {
        var scopes = new TestScopes();
        return scopes.Add(NewHistory(new JobIndexQuery(_db), TestCaches.Records(scopes: scopes), user, ownsDataset,
            canWrite, names, servers));
    }

    private TaskHistory NewHistory(IJobIndexQuery query, IRecordCache cache, User? user, bool ownsDataset,
        bool canWrite, TaskUserNames? names = null, ILiveJobServers? servers = null)
    {
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.GetPendingBuildInfo()).Returns([]);
        var dataset = new Dataset { Slug = Ds, Organization = new Organization { Slug = Org } };
        var access = new Mock<IDatasetAccessResolver>();
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<AccessType>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, () => ddb.Object));
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<PermissionAction>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, () => ddb.Object));
        var indexes = Mock.Of<IDdbManager>(m => m.Open(Org, It.IsAny<Guid>()) == ddb.Object);
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(user!);
        auth.Setup(a => a.IsOwnerOrAdmin(It.IsAny<Dataset>())).ReturnsAsync(ownsDataset);
        auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), AccessType.Write)).ReturnsAsync(canWrite);
        return new TaskHistory(query, cache, new TaskAuthorizer(access.Object, query, auth.Object), null!,
            new TaskListWaits(TestJobs.BuildTaskWaits(_db, ddbManager: indexes), TestJobs.BuildTurns(servers)),
            TestSettings.Options<ProcessingPlatformSettings>(new AppSettings()), names);
    }

    private static Mock<TaskUserNames> Names()
    {
        var names = new Mock<TaskUserNames>(MockBehavior.Loose, [null!]);
        names.Setup(n => n.ResolveAsync(It.IsAny<System.Collections.Generic.IEnumerable<string?>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new System.Collections.Generic.Dictionary<string, string> { ["u-admin"] = "admin" });
        return names;
    }

    /// <summary>
    /// The page is computed once for the readers that ask for it together. The reader that started the computation
    /// goes away (its request ends, and its scope with its database context) while another reader still waits: that
    /// reader gets the page, which the computation reads with the services of the cache's own scope. Before, it read
    /// with the first reader's context, disposed by then, and failed every reader still waiting.
    /// </summary>
    [Test]
    public async Task ThePage_ReachesTheReaderStillWaiting_AfterTheReaderThatStartedItLeft()
    {
        Add("running", "Processing", userId: "owner");
        var guard = TimeSpan.FromSeconds(30);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Each scope (a request, or the cache's own) has its database context on the test's database, and its query of
        // the page waits until the test lets it run
        var connection = _db.Database.GetDbConnection();
        var services = new ServiceCollection().AddLogging().AddDistributedMemoryCache().AddRecordCache();
        services.AddScoped(_ =>
            new RegistryContext(new DbContextOptionsBuilder<RegistryContext>().UseSqlite(connection).Options));
        services.AddScoped<IJobIndexQuery>(sp =>
        {
            var query = new JobIndexQuery(sp.GetRequiredService<RegistryContext>());
            var gated = new Mock<IJobIndexQuery>();
            gated.Setup(q => q.QueryAsync(It.IsAny<JobIndexQueryFilter>(), It.IsAny<CancellationToken>()))
                .Returns(async (JobIndexQueryFilter filter, CancellationToken token) =>
                {
                    started.TrySetResult();
                    await release.Task;
                    return await query.QueryAsync(filter, token);
                });
            return gated.Object;
        });
        services.AddScoped(sp => NewHistory(sp.GetRequiredService<IJobIndexQuery>(),
            sp.GetRequiredService<IRecordCache>(), null, ownsDataset: false, canWrite: false));
        await using var provider = services.BuildServiceProvider();

        using var leaves = new CancellationTokenSource();
        var leaving = provider.CreateAsyncScope();
        var first = leaving.ServiceProvider.GetRequiredService<TaskHistory>()
            .ListPageAsync(Org, Ds, null, null, 0, 50, leaves.Token);
        await started.Task.WaitAsync(guard);
        // Its miss is synchronous up to the point where it joins the computation in progress
        await using var staying = provider.CreateAsyncScope();
        var second = staying.ServiceProvider.GetRequiredService<TaskHistory>().ListPageAsync(Org, Ds, null, null, 0, 50);

        await leaves.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first);
        await leaving.DisposeAsync();
        release.SetResult();

        (await second.WaitAsync(guard)).Items.ShouldHaveSingleItem().TaskId.ShouldBe("running");
    }

    [Test]
    public async Task AReadOnlyMember_GetsNoActionOnTheTasksOfOthers_AndNoCancelOrRetry()
    {
        Add("running", "Processing", userId: "owner");
        Add("failed", "Failed", userId: "owner");
        Add("build", "Failed");

        var page = (await History(new User { Id = "reader" }, ownsDataset: false, canWrite: false)
            .ListPageAsync(Org, Ds, null, null, 0, 50)).Items;

        page.Single(t => t.TaskId == "running").Actions.ShouldBeEmpty();
        page.Single(t => t.TaskId == "failed").Actions.ShouldBeEmpty();
        // A system task: its log, which the server lets every reader of the dataset read (D-033)
        page.Single(t => t.TaskId == "build").Actions.ShouldBe(["viewLog"]);
    }

    [Test]
    public async Task TheOwnerOfTheDataset_GetsTheActionsOfEachState()
    {
        Add("running", "Processing", userId: "someone");
        Add("failed", "Failed", userId: "someone");
        Add("cancelled", "Deleted", userId: "someone", r => r.CancelledBy = "u-admin");

        var page = (await History(new User { Id = "u-admin" }, ownsDataset: true, canWrite: true)
            .ListPageAsync(Org, Ds, null, null, 0, 50)).Items;

        page.Single(t => t.TaskId == "running").Actions.ShouldBe(["viewLog", "cancel"]);
        page.Single(t => t.TaskId == "failed").Actions.ShouldBe(["viewLog", "retry", "delete"]);
        // A cancelled task gets no Retry: the user starts the tool again (D-037)
        page.Single(t => t.TaskId == "cancelled").Actions.ShouldBe(["viewLog", "delete"]);
    }

    [Test]
    public async Task TheSummaryOfACommittedTask_OffersNeitherCancelNorRetry()
    {
        var committed = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson();
        Add("publishing", "Processing", userId: "someone", r => r.WriteRecordJson = committed);
        Add("lost", "Failed", userId: "someone", r => r.WriteRecordJson = committed);
        Add("open", "Failed", userId: "someone", r => r.WriteRecordJson = new TaskWriteRecord().ToJson());

        var history = History(new User { Id = "u-admin" }, ownsDataset: true, canWrite: true);
        var page = (await history.ListPageAsync(Org, Ds, null, null, 0, 50)).Items;

        page.Single(t => t.TaskId == "publishing").Actions.ShouldBe(["viewLog"]);
        page.Single(t => t.TaskId == "lost").Actions.ShouldBe(["viewLog", "delete"]);
        page.Single(t => t.TaskId == "open").Actions.ShouldBe(["viewLog", "retry", "delete"]);
        (await history.GetStatusAsync(Org, Ds, "lost")).Actions.ShouldBe(["viewLog", "delete"]);
    }

    [Test]
    public async Task TheSummary_CarriesTheLabel_TheWait_AndWhoCancelled()
    {
        Add("merge", "Processing", set: r => { r.TargetLabel = "→ out.tif"; r.WaitingForNode = true; });
        Add("cancelled", "Deleted", set: r => { r.CancelledBy = "u-admin"; r.ProgressPercent = 42; });
        Add("synced", "Deleted");

        var page = (await History(null, false, false, Names().Object).ListPageAsync(Org, Ds, null, null, 0, 50)).Items;

        page.Single(t => t.TaskId == "merge").ShouldSatisfyAllConditions(
            t => t.TargetLabel.ShouldBe("→ out.tif"),
            t => t.WaitingForNode.ShouldBeTrue());
        page.Single(t => t.TaskId == "cancelled").ShouldSatisfyAllConditions(
            t => t.CancelledBy.ShouldBe("admin"),
            t => t.ProgressPercent.ShouldBe(42));
        // A Deleted task that no user cancelled (job sync, recoveries, clean-up) keeps no name: its label stays Deleted
        page.Single(t => t.TaskId == "synced").CancelledBy.ShouldBeNull();
    }

    [Test]
    public async Task TheStatusOfACancelledTask_SaysWhoCancelledIt_InItsLog()
    {
        Add("cancelled", "Deleted", set: r => r.CancelledBy = "u-admin");

        var status = await History(new User { Id = "u-admin" }, true, true, Names().Object)
            .GetStatusAsync(Org, Ds, "cancelled");

        status.CancelledBy.ShouldBe("admin");
        status.LogTail[^1].ShouldEndWith("Cancelled by admin");
        status.Actions.ShouldBe(["viewLog", "delete"]);
    }

    // ---- The log of a cancelled task ends at the cancel ----

    private static readonly DateTime CancelledAt = new(2026, 12, 9, 11, 21, 56, 300, DateTimeKind.Utc);

    // The tail a run wrote: a line at each of the given seconds after 11:21:00, as the progress sink stamps them
    private static string Tail(params int[] seconds)
    {
        var buffer = new Registry.Web.Services.HeavyTasks.Adapters.LogRingBuffer();
        foreach (var s in seconds)
            buffer.Append($"line at {s}", unixMs: new DateTimeOffset(2026, 12, 9, 11, 21, 0, TimeSpan.Zero)
                .AddSeconds(s).ToUnixTimeMilliseconds());
        return buffer.ToJson();
    }

    [Test]
    public async Task TheLogOfACancelledTask_LeavesOutWhatTheRunWroteAfterTheCancel_AndEndsWithTheCancelLine()
    {
        // A photogrammetry run polled its node until it learnt of the cancel, then copied the node's last output: four
        // lines stamped after the cancel, the last one at 11:22:00
        Add("cancelled", "Deleted", set: r =>
        {
            r.CancelledBy = "u-admin";
            r.DeletedAtUtc = CancelledAt;
            r.LogTailJson = Tail(50, 56, 57, 58, 59, 60);
        });
        var history = History(new User { Id = "u-admin" }, true, true, Names().Object);

        var status = await history.GetStatusAsync(Org, Ds, "cancelled");

        status.LogTail.ShouldBe(
        [
            "[11:21:50] line at 50",
            "[11:21:56] line at 56",
            "[11:21:56] Cancelled by admin (the 4 lines the run wrote after the cancel are not shown)"
        ]);
        status.LogTail.Select(l => l[..10]).ShouldBeInOrder(SortDirection.Ascending, StringComparer.Ordinal);

        // The cursor counts the lines shown: what the run writes after the cancel never moves it
        var log = await history.GetLogAsync(Org, Ds, "cancelled", 0);
        log.Lines.ShouldBe(status.LogTail);
        log.Cursor.ShouldBe(3);
        _db.JobIndices.Where(j => j.JobId == "cancelled")
            .ExecuteUpdate(s => s.SetProperty(j => j.LogTailJson, Tail(50, 56, 57, 58, 59, 60, 61)));
        var later = await history.GetLogAsync(Org, Ds, "cancelled", log.Cursor);
        later.Cursor.ShouldBe(3);
        later.Lines.ShouldBeEmpty();
        (await history.GetStatusAsync(Org, Ds, "cancelled")).LogTail[^1]
            .ShouldBe("[11:21:56] Cancelled by admin (the 5 lines the run wrote after the cancel are not shown)");
    }

    [Test]
    public async Task TheLogOfACancelledTask_WithNothingWrittenAfterTheCancel_KeepsEveryLine_AndOneLineAfterTheCancelIsSaidSo()
    {
        Add("quiet", "Deleted", set: r =>
        {
            r.CancelledBy = "u-admin";
            r.DeletedAtUtc = CancelledAt;
            r.LogTailJson = Tail(50, 56);
        });
        Add("one", "Deleted", set: r =>
        {
            r.CancelledBy = "u-admin";
            r.DeletedAtUtc = CancelledAt;
            r.LogTailJson = Tail(50, 57);
        });
        var history = History(new User { Id = "u-admin" }, true, true, Names().Object);

        (await history.GetStatusAsync(Org, Ds, "quiet")).LogTail.ShouldBe(
            ["[11:21:50] line at 50", "[11:21:56] line at 56", "[11:21:56] Cancelled by admin"]);
        (await history.GetStatusAsync(Org, Ds, "one")).LogTail[^1]
            .ShouldBe("[11:21:56] Cancelled by admin (the line the run wrote after the cancel is not shown)");
    }

    [Test]
    public async Task TheLogOfATaskNoUserCancelled_IsWhollyShown()
    {
        // Deleted by the job sync, a recovery or a clean-up: there is no cancel line to end the log
        Add("synced", "Deleted", set: r =>
        {
            r.DeletedAtUtc = CancelledAt;
            r.LogTailJson = Tail(50, 57);
        });

        (await History(new User { Id = "u-admin" }, true, true, Names().Object).GetStatusAsync(Org, Ds, "synced"))
            .LogTail.ShouldBe(["[11:21:50] line at 50", "[11:21:57] line at 57"]);
    }

    // ---- The build a queued build waits behind ----

    private void AddBuild(string id, string state, string path, string method = "DdbJobs.Build",
        int startedMinutesAgo = 0) =>
        Add(id, state, set: r =>
        {
            r.ToolId = "build";
            r.Path = path;
            r.MethodDisplay = method;
            r.ProcessingAtUtc = state == "Processing" ? DateTime.UtcNow.AddMinutes(-startedMinutesAgo) : null;
        });

    private async Task<TaskSummaryDto> Listed(FakeLiveJobServers servers, string id) =>
        (await History(null, false, false, servers: servers).ListPageAsync(Org, Ds, null, null, 0, 50)).Items
        .Single(t => t.TaskId == id);

    [Test]
    public async Task AQueuedBuild_WithAFreeWorkerOnItsQueue_DoesNotSayItWaitsBehindAnotherBuild()
    {
        // Two builds of one user, four build workers: the second one waits only for a worker to pick it up
        AddBuild("live", "Processing", "g1-live.tif");
        AddBuild("trunc", "Enqueued", "trunc.tif");
        AddBuild("tool", "Enqueued", "dsm.tif", method: "HeavyTaskJobWrapper.Run");
        var servers = new FakeLiveJobServers { Workers = { [Utilities.JobQueues.Builds] = new QueueWorkers(4, 1) } };

        (await Listed(servers, "trunc")).ShouldSatisfyAllConditions(
            t => t.State.ShouldBe("Enqueued"),
            t => t.PhaseMessage.ShouldBeNull());
        (await Listed(servers, "tool")).PhaseMessage.ShouldBeNull();
    }

    [Test]
    public async Task AQueuedBuild_WhenEveryWorkerOfItsQueueRunsAJob_SaysWhichBuildOfTheDatasetItWaitsBehind()
    {
        AddBuild("first", "Processing", "orthos/big.tif", startedMinutesAgo: 5);
        AddBuild("second", "Processing", "orthos/other.tif", startedMinutesAgo: 1);
        AddBuild("queued", "Enqueued", "trunc.tif");
        AddBuild("tool", "Enqueued", "dsm.tif", method: "HeavyTaskJobWrapper.Run");
        // No background rebuild of the dataset runs: the job on the rebuild worker is of another dataset
        AddBuild("rebuild", "Enqueued", "m.obj", method: "DdbJobs.RebuildInBackground");
        var servers = new FakeLiveJobServers
        {
            Workers =
            {
                [Utilities.JobQueues.Builds] = new QueueWorkers(2, 2),
                [Utilities.JobQueues.Rebuilds] = new QueueWorkers(1, 1)
            }
        };

        var page = (await History(null, false, false, servers: servers).ListPageAsync(Org, Ds, null, null, 0, 50))
            .Items;

        page.Single(t => t.TaskId == "queued").PhaseMessage.ShouldBe("Waiting behind orthos/big.tif");
        page.Single(t => t.TaskId == "tool").PhaseMessage.ShouldBe("Waiting behind orthos/big.tif");
        page.Single(t => t.TaskId == "rebuild").PhaseMessage.ShouldBeNull();
        page.Single(t => t.TaskId == "first").PhaseMessage.ShouldBeNull();
        servers.WorkerReads.ShouldBe(1, "the workers of the builds queue are read once, those of the rebuilds never");
    }

    [Test]
    public async Task AQueuedBuild_WithNoWorkerOnItsQueue_OrNoBuildOfTheDatasetRunning_WaitsBehindNoBuild()
    {
        AddBuild("live", "Processing", "g1-live.tif");
        AddBuild("queued", "Enqueued", "trunc.tif");
        // A web host whose job hosts are all down: no live server takes the builds queue
        (await Listed(new FakeLiveJobServers(), "queued")).PhaseMessage.ShouldBeNull();

        _db.JobIndices.Where(j => j.JobId == "live").ExecuteDelete();
        var full = new FakeLiveJobServers { Workers = { [Utilities.JobQueues.Builds] = new QueueWorkers(1, 1) } };
        (await Listed(full, "queued")).PhaseMessage.ShouldBeNull("the worker runs a build of another dataset");
        full.WorkerReads.ShouldBe(0, "a dataset with no running build reads no worker");
    }

    [Test]
    public async Task ATaskOfSomebodyElse_IsRefusedWithASentence()
    {
        Add("theirs", "Failed", userId: "owner");

        var ex = await Should.ThrowAsync<Registry.Web.Exceptions.ForbiddenException>(() =>
            History(new User { Id = "reader" }, false, true).GetStatusAsync(Org, Ds, "theirs"));
        ex.Message.ShouldBe(TaskAuthorizer.NotYoursMessage);
    }

    // ---- The state filter: a task queued on a node is Enqueued (FR-PRC-37) ----

    [Test]
    public async Task TheEnqueuedFilter_ReturnsATaskQueuedOnANode_AndTheProcessingFilterLeavesItOut()
    {
        Add("queued", "Enqueued");
        Add("on-node", "Processing", set: r => r.WaitingForNode = true);
        Add("running", "Processing");
        var query = new JobIndexQuery(_db);

        (await query.QueryAsync(new JobIndexQueryFilter(Org, Ds, State: "Enqueued"))).Select(j => j.JobId)
            .ShouldBe(["queued", "on-node"], ignoreOrder: true);
        (await query.QueryAsync(new JobIndexQueryFilter(Org, Ds, State: "Processing"))).Select(j => j.JobId)
            .ShouldBe(["running"]);
        (await query.QueryGlobalAsync(new JobIndexGlobalQueryFilter(new JobTaskFilter(State: "Enqueued"))))
            .Select(j => j.JobId).ShouldBe(["queued", "on-node"], ignoreOrder: true);
        (await query.CountGlobalAsync(new JobTaskFilter(State: "Processing"))).ShouldBe(1);
    }

    // ---- The record (JobIndexWriter) ----

    [Test]
    public async Task ARequeue_ShowsTheTaskEnqueuedAtOnce_AndClearsWhatTheFailedRunLeft()
    {
        Add("failed", "Failed", set: r =>
        {
            r.ErrorType = "X"; r.ErrorMessage = "Boom"; r.ProgressPercent = 40; r.WaitingForNode = true;
            r.CancelledBy = "u1"; r.FailedAtUtc = DateTime.UtcNow; r.TargetLabel = "→ out.tif";
        });

        await Writer().ResetForRequeueAsync("failed", DateTime.UtcNow.AddSeconds(1));

        Row("failed").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Enqueued"),
            r => r.ErrorType.ShouldBeNull(),
            r => r.ErrorMessage.ShouldBeNull(),
            r => r.ProgressPercent.ShouldBeNull(),
            r => r.FailedAtUtc.ShouldBeNull(),
            r => r.WaitingForNode.ShouldBeFalse(),
            r => r.CancelledBy.ShouldBeNull(),
            r => r.TargetLabel.ShouldBe("→ out.tif"));
    }

    [Test]
    public async Task ARequeue_NeverMovesBackARunThatStarted()
    {
        Add("running", "Processing", set: r => r.ProgressPercent = 10);

        await Writer().ResetForRequeueAsync("running", DateTime.UtcNow.AddSeconds(1));

        Row("running").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Processing"),
            r => r.ProgressPercent.ShouldBe(10));
    }

    [Test]
    public async Task ARequeue_KeepsAFailureOfTheNewRunStampedAfterIt()
    {
        // The re-queued run was taken and failed again before the reset of the retry reached the row
        var requeuedAt = new DateTime(2026, 11, 9, 10, 0, 0, DateTimeKind.Utc);
        Add("refailed", "Failed", set: r =>
        {
            r.LastStateChangeUtc = new DateTime(2026, 11, 9, 10, 0, 2, DateTimeKind.Utc);
            r.FailedAtUtc = r.LastStateChangeUtc;
            r.ErrorType = "NodeOdxException"; r.ErrorMessage = "Out of memory";
        });

        await Writer().ResetForRequeueAsync("refailed", requeuedAt);

        Row("refailed").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Failed"),
            r => r.ErrorType.ShouldBe("NodeOdxException"),
            r => r.ErrorMessage.ShouldBe("Out of memory"),
            r => r.FailedAtUtc.ShouldBe(new DateTime(2026, 11, 9, 10, 0, 2, DateTimeKind.Utc)));
    }

    [Test]
    public async Task ARequeue_ResetsAFailureFromBeforeIt()
    {
        var requeuedAt = new DateTime(2026, 11, 9, 10, 0, 0, DateTimeKind.Utc);
        Add("failed-before", "Failed", set: r =>
        {
            r.LastStateChangeUtc = new DateTime(2026, 11, 9, 9, 59, 58, DateTimeKind.Utc);
            r.ErrorMessage = "Out of memory";
        });

        await Writer().ResetForRequeueAsync("failed-before", requeuedAt);

        Row("failed-before").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Enqueued"),
            r => r.ErrorMessage.ShouldBeNull());
    }

    [Test]
    public async Task ARequeue_KeepsWhoCancelledTheQueuedRun()
    {
        // The row is Enqueued already (stamped by the job store) and a user cancelled the new run meanwhile
        Add("queued", "Enqueued", set: r => r.CancelledBy = "u-admin");

        await Writer().ResetForRequeueAsync("queued", DateTime.UtcNow.AddSeconds(1));

        Row("queued").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Enqueued"),
            r => r.CancelledBy.ShouldBe("u-admin"));
    }

    [Test]
    public async Task TheWaitOnANode_IsSetOnAProcessingTask_AndItsEndStartsTheProcessing()
    {
        var created = DateTime.UtcNow.AddMinutes(-10);
        Add("photo", "Processing", set: r => r.ProcessingAtUtc = created);
        var writer = Writer();

        (await writer.SetWaitingForNodeAsync("photo", true, DateTime.UtcNow)).ShouldBeTrue();
        Row("photo").WaitingForNode.ShouldBeTrue();

        var started = DateTime.UtcNow;
        (await writer.SetWaitingForNodeAsync("photo", false, started)).ShouldBeTrue();
        Row("photo").ShouldSatisfyAllConditions(
            r => r.WaitingForNode.ShouldBeFalse(),
            r => r.ProcessingAtUtc!.Value.ShouldBe(started, TimeSpan.FromMilliseconds(1)));

        // Running again: no second start
        (await writer.SetWaitingForNodeAsync("photo", false, DateTime.UtcNow.AddMinutes(1))).ShouldBeFalse();
    }

    [Test]
    public async Task TheWaitOnANode_IsNotSetOnAnEndedTask_AndANewStateEndsIt()
    {
        Add("done", "Succeeded");
        Add("photo", "Processing", set: r => r.WaitingForNode = true);
        var writer = Writer();

        (await writer.SetWaitingForNodeAsync("done", true, DateTime.UtcNow)).ShouldBeFalse();
        await writer.UpdateStateAsync("photo", DeletedState.StateName, DateTime.UtcNow);

        Row("photo").WaitingForNode.ShouldBeFalse();
    }

    [Test]
    public async Task WhoCancelled_IsSetOnlyOnAnActiveTask_AndStaysOnceItIsDeleted()
    {
        Add("running", "Processing");
        Add("done", "Succeeded");
        Add("cancelled", "Deleted", set: r => r.CancelledBy = "u1");
        var writer = Writer();

        (await writer.SetCancelledByAsync("running", "u1")).ShouldBeTrue();
        Row("running").CancelledBy.ShouldBe("u1");
        (await writer.SetCancelledByAsync("done", "u1")).ShouldBeFalse();
        (await writer.SetCancelledByAsync("cancelled", null)).ShouldBeFalse();
        Row("cancelled").CancelledBy.ShouldBe("u1");
        (await writer.SetCancelledByAsync("running", null)).ShouldBeTrue();
        Row("running").CancelledBy.ShouldBeNull();
    }

    // ---- The cancel (TaskLifecycle, D-038) ----

    private TaskLifecycle Lifecycle(Mock<IBackgroundJobsProcessor> processor, string userId)
    {
        var dataset = new Dataset { Slug = Ds, Organization = new Organization { Slug = Org } };
        var access = new Mock<IDatasetAccessResolver>();
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<AccessType>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, Mock.Of<IDDB>));
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<PermissionAction>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, Mock.Of<IDDB>));
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(new User { Id = userId });
        auth.Setup(a => a.IsOwnerOrAdmin(It.IsAny<Dataset>())).ReturnsAsync(true);
        return new TaskLifecycle(new TaskAuthorizer(access.Object, new JobIndexQuery(_db), auth.Object),
            Writer(), null!, TestJobs.Canceller(_db, processor.Object), NullLogger<TaskLifecycle>.Instance);
    }

    [Test]
    public async Task TheCancelOfAUser_RecordsWhoCancelled()
    {
        Add("running", "Processing", userId: "owner");
        var processor = new Mock<IBackgroundJobsProcessor>();
        processor.Setup(p => p.Delete("running", ProcessingState.StateName)).Returns(true);

        (await Lifecycle(processor, "u-admin").CancelAsync(Org, Ds, "running")).ShouldBeTrue();

        Row("running").CancelledBy.ShouldBe("u-admin");
    }

    [Test]
    public async Task TheCancelOfATaskThatEndedMeanwhile_RecordsNobody()
    {
        Add("ending", "Processing", userId: "owner");
        var processor = new Mock<IBackgroundJobsProcessor>();
        // No state the cancel knows: the job ended by itself between the read and the cancel
        processor.Setup(p => p.GetJobStatus("ending")).Returns(JobStatus.Succeeded);

        (await Lifecycle(processor, "u-admin").CancelAsync(Org, Ds, "ending")).ShouldBeFalse();

        Row("ending").CancelledBy.ShouldBeNull();
    }

    [Test]
    public async Task TheCancelOfACommittedTask_Is409_AndRecordsNobody()
    {
        Add("publishing", "Processing", userId: "owner",
            r => r.WriteRecordJson = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson());
        var processor = new Mock<IBackgroundJobsProcessor>();

        var ex = await Should.ThrowAsync<Registry.Web.Exceptions.ConflictException>(() =>
            Lifecycle(processor, "u-admin").CancelAsync(Org, Ds, "publishing"));

        ex.Message.ShouldBe(TaskLifecycle.CommittedMessage);
        ex.NoRetry.ShouldBeTrue();
        Row("publishing").CancelledBy.ShouldBeNull();
        processor.Verify(p => p.Delete(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task ATaskThatTheJobSyncEnds_IsDeletedWithoutWhoCancelled()
    {
        Add("lost", "Processing", userId: "owner", r => r.LastStateChangeUtc = DateTime.UtcNow.AddHours(-1));
        var sync = new JobIndexSyncService(new JobIndexQuery(_db), Writer(),
            new Hangfire.InMemory.InMemoryStorage(), NullLogger<JobIndexSyncService>.Instance);

        (await sync.CloseLostAsync(DateTime.UtcNow)).ShouldBe(1);

        Row("lost").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Deleted"),
            r => r.CancelledBy.ShouldBeNull());
    }

    [Test]
    public async Task TheCancelOfATaskWhoseJobIsGone_EndsItDeleted_WithWhoCancelled()
    {
        Add("lost", "Enqueued", userId: "owner");
        var processor = new Mock<IBackgroundJobsProcessor>();

        (await Lifecycle(processor, "u-admin").CancelAsync(Org, Ds, "lost")).ShouldBeTrue();

        Row("lost").ShouldSatisfyAllConditions(
            r => r.CurrentState.ShouldBe("Deleted"),
            r => r.CancelledBy.ShouldBe("u-admin"));
    }

    // ---- The wait on a processing node (FR-PRC-37) ----

    private sealed class Reports : IProgress<HeavyToolProgress>
    {
        public readonly System.Collections.Generic.List<HeavyToolProgress> All = [];
        public void Report(HeavyToolProgress value) => All.Add(value);
    }

    [Test]
    public async Task TheNodeRunner_ReportsTheWaitWhileTheNodeKeepsTheTaskQueued_AndItsEndAtTheFirstRun()
    {
        var client = new Mock<INodeOdxClient>();
        client.Setup(c => c.CreateTaskAsync(It.IsAny<NodeOdxEndpoint>(), "run", It.IsAny<System.Collections.Generic.IReadOnlyList<string>>(),
            null, It.IsAny<IProgress<NodeOdxUploadProgress>?>(), It.IsAny<CancellationToken>())).ReturnsAsync("uuid-1");
        client.SetupSequence(c => c.GetTaskInfoAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NodeOdxTaskInfo("uuid-1", NodeOdxTaskStatusCode.Queued, null, 0, 2))
            .ReturnsAsync(new NodeOdxTaskInfo("uuid-1", NodeOdxTaskStatusCode.Running, null, 10, 2))
            .ReturnsAsync(new NodeOdxTaskInfo("uuid-1", NodeOdxTaskStatusCode.Completed, null, 100, 2));
        client.Setup(c => c.GetTaskOutputAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<int>(),
            It.IsAny<CancellationToken>())).ReturnsAsync([]);
        client.Setup(c => c.DownloadAssetAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", "all.zip", It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, string, string, string, CancellationToken>((_, _, _, path, ct) =>
                System.IO.File.WriteAllBytesAsync(path, [1], ct));
        var platform = TestSettings.Options<ProcessingPlatformSettings>(new AppSettings
        {
            ProcessingPlatform = new ProcessingPlatformSettings { RemoteNodePollIntervalSeconds = 1 }
        });
        var runner = new NodeOdxTaskRunner(client.Object, TestScratch.Provider, platform);
        var reports = new Reports();

        using (await runner.RunAsync(new NodeOdxEndpoint("n1", "http://node", null, null), "run", ["a.jpg", "b.jpg"], 2,
                   null, reports, CancellationToken.None))
        {
        }

        // Submitting says nothing; the queue of the node is a wait; the first run, and what follows, is not
        reports.All.Select(r => r.WaitingForNode).ShouldBe([null, true, true, false, false, null]);
    }

    // ---- Labels (FR-PRC-22, FR-PRC-43) ----

    private static HeavyToolRequest Request(string toolId, string? path, object parameters) =>
        new(toolId, "1", Org, Ds, path, JsonSerializer.SerializeToElement(parameters));

    [Test]
    public void APhotogrammetryRun_IsLabelledByItsName_Folder_Output_AndProfile()
    {
        var tool = new PhotogrammetryTool(null!, null!, null!, TestPaths.Policy, TestPhotogrammetry.Sources);

        tool.Label(Request("photogrammetry", null, new
        {
            name = "limit-1", folder = "images", destPath = "photogrammetry_output", profile = "Fast Orthophoto"
        })).ShouldBe("limit-1 · images/ → photogrammetry_output (Fast Orthophoto)");
        tool.Label(Request("photogrammetry", null, new { createNewDataset = true, newDatasetName = "run-2" }))
            .ShouldBe("→ new dataset run-2");
    }

    [Test]
    public void ABuildWithoutAnEntry_IsThePendingBuildsCheck()
    {
        var tool = new BuildTool(Mock.Of<IBuildOutcomeClassifier>());
        tool.Label(Request("build", null, new { })).ShouldBe("Pending builds check");
        tool.Label(Request("build", "a.tif", new { })).ShouldBeNull();
    }
}
