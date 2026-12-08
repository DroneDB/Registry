using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The retry of a failed task goes through the slots of its user like a new task does: it runs at once when the user has
/// a free slot and waits when it has none, so a retry never takes a slot beyond the limit. A retry of a task that
/// deletes sources asks for the right to delete again, as its submit did.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserSlotsRetryTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public class UserSlotsRetryTests
{
    private UserSlotsEnv _env = null!;
    private RegistryContext _db = null!;
    private Mock<IDatasetAccessResolver> _access = null!;
    private Mock<IHeavyTool> _tool = null!;
    private Mock<IHeavyTool> _rescan = null!;
    private Mock<IHeavyTaskRunner> _runner = null!;
    private TaskRetry _retry = null!;

    [SetUp]
    public void SetUp()
    {
        _env = new UserSlotsEnv();
        _db = new RegistryContext(_env.Db.Options);

        _access = new Mock<IDatasetAccessResolver>();
        var dataset = new Dataset { Slug = UserSlotsEnv.Ds, InternalRef = Guid.NewGuid() };
        _access.Setup(a => a.ResolveAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, AccessType.Write, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatasetAccess(dataset, () => Mock.Of<IDDB>()));
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.GetCurrentUser()).ReturnsAsync((User)null!);
        auth.Setup(a => a.IsOwnerOrAdmin(It.IsAny<Dataset>())).ReturnsAsync(true);

        _tool = new Mock<IHeavyTool>();
        _tool.SetupGet(t => t.Id).Returns("archive-extract");
        _tool.SetupGet(t => t.Version).Returns("1");
        _tool.SetupGet(t => t.AddsDatasetFiles).Returns(true);
        // A rescan: its scan is its commit, and a run that starts again scans again
        _rescan = new Mock<IHeavyTool>();
        _rescan.SetupGet(t => t.Id).Returns(HeavyToolIds.RescanIndex);
        _rescan.SetupGet(t => t.Version).Returns("1");
        _rescan.SetupGet(t => t.CommitsItsResult).Returns(true);
        _rescan.SetupGet(t => t.RunsAgainAfterItsCommit).Returns(true);
        _rescan.Setup(t => t.SourcesDeletedAfterCommit(It.IsAny<HeavyToolRequest>())).Returns([]);
        var registry = new Mock<IHeavyToolRegistry>();
        registry.Setup(r => r.Resolve("archive-extract", It.IsAny<string?>())).Returns(_tool.Object);
        registry.Setup(r => r.Resolve(HeavyToolIds.RescanIndex, It.IsAny<string?>())).Returns(_rescan.Object);
        registry.SetupGet(r => r.All).Returns([_tool.Object, _rescan.Object]);

        // The submit checks pass, and the enqueue the retry hands over runs at once, as the runner's does
        _runner = new Mock<IHeavyTaskRunner>();
        _runner.Setup(r => r.CheckSubmitAsync(It.IsAny<HeavyTaskSubmitRequest>(),
                It.IsAny<Func<HeavyTaskAdmission, CancellationToken, Task<string>>>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns<HeavyTaskSubmitRequest, Func<HeavyTaskAdmission, CancellationToken, Task<string>>, string?, CancellationToken>(
                async (request, enqueue, own, ct) =>
                    new HeavyTaskSubmitResult(await enqueue(null!, ct), request.ToolId, "1", false, null));

        var authorizer = new TaskAuthorizer(_access.Object, new JobIndexQuery(_db), auth.Object, registry.Object);
        var processor = new BackgroundJobsProcessor(_env.Client, _env.Enqueuer, _env.Storage, _env.Slots);
        _retry = new TaskRetry(authorizer, processor, new JobIndexWriter(_db, NullLogger<JobIndexWriter>.Instance,
                Mock.Of<IRecordCache>()),
            new TaskWriteRecordStore(_db, Mock.Of<IRecordCache>(), NullLogger<TaskWriteRecordStore>.Instance),
            NullLogger<TaskRetry>.Instance, _runner.Object, new HttpContextAccessor());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        _env.Dispose();
    }

    private void Fail(string id)
    {
        _env.Process(id);
        _env.Client.ChangeState(id, new FailedState(new InvalidOperationException("boom")), ProcessingState.StateName);
    }

    // Three tasks hold the slots, one of them failed: its slot goes to the task that waits, so the user is full again
    private (string Failed, string[] Others) FullWithAFailedTask()
    {
        var ids = _env.Submit(4);
        Fail(ids[0]);
        using (var context = new RegistryContext(_env.Db.Options))
            new JobIndexWriter(context, NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>())
                .UpdateErrorAsync(ids[0], "InvalidOperationException", "boom").GetAwaiter().GetResult();
        _env.RowState(ids[3]).ShouldBe("Enqueued", "the failure freed the slot of the failed task");
        return (ids[0], ids[1..]);
    }

    [Test]
    public async Task TheRetryOfAFailedTask_WhenTheUserHasNoFreeSlot_WaitsForOne()
    {
        var (failed, others) = FullWithAFailedTask();
        _env.Occupied().ShouldBe(3);

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, failed)).ShouldBeTrue();

        _env.RowState(failed).ShouldBe("Waiting");
        _env.HangfireState(failed).ShouldBe(WaitingState.StateName);
        _env.Row(failed)!.ErrorMessage.ShouldBeNull("the failure of the earlier run is cleared");
        _env.Occupied().ShouldBe(3);
        _env.SlotsLog.Entries.ShouldContain(e => e.Message.Contains(failed) && e.Message.Contains("waits"));

        // It starts when a task of the user ends, as any waiting task does
        _env.Run(others[0]);
        _env.RowState(failed).ShouldBe("Enqueued");
        _env.HangfireState(failed).ShouldBe("Enqueued");
    }

    [Test]
    public async Task TheRetryOfAFailedTask_WhenTheUserHasAFreeSlot_RunsAtOnce()
    {
        var ids = _env.Submit(2);
        Fail(ids[0]);

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, ids[0])).ShouldBeTrue();

        _env.RowState(ids[0]).ShouldBe("Enqueued");
        _env.HangfireState(ids[0]).ShouldBe("Enqueued");
    }

    [Test]
    public async Task ARetriedTaskThatWaits_IsNotRetriedAgain()
    {
        var (failed, _) = FullWithAFailedTask();
        await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, failed);

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, failed));

        // The row says Waiting, the job store says it already runs again: refused by the live state
        ex.Message.ShouldBe(TaskRetry.RunsAgainMessage);
    }

    [Test]
    public async Task ARetryThatCannotTakeTheLockOfTheUser_IsATransientError_AndTheTaskStaysFailed()
    {
        var (failed, _) = FullWithAFailedTask();

        using (_env.Lock.Acquire(UserSlotsEnv.User))
            await Should.ThrowAsync<TransientException>(() =>
                Task.Run(() => _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, failed)));

        _env.HangfireState(failed).ShouldBe("Failed");
        _env.RowState(failed).ShouldBe("Failed");
    }

    // ---------------------------------------------------------------- the right to delete

    // A task that deleted sources after its commit needs delete access again to be retried
    private string FailedArchiveTask(string[] sources, string? writeRecordJson = null)
    {
        _tool.Setup(t => t.SourcesDeletedAfterCommit(It.IsAny<HeavyToolRequest>())).Returns(sources);
        return FailedHeavyTask("archive-extract", new { sourcePath = "a.zip", deleteArchive = true }, writeRecordJson);
    }

    // A failed heavy task of the tool, in the job store and in the index, with its write record
    private string FailedHeavyTask(string toolId, object prms, string? writeRecordJson)
    {
        var request = new HeavyToolRequest(toolId, "1", UserSlotsEnv.Org, UserSlotsEnv.Ds, null,
            JsonSerializer.SerializeToElement(prms));
        var json = JsonSerializer.Serialize(request);
        var id = _env.Client.Create(Job.FromExpression<HeavyTaskJobWrapper>(
            w => w.Run(toolId, "1", json, null!, CancellationToken.None)),
            new FailedState(new InvalidOperationException("boom")));
        using var context = new RegistryContext(_env.Db.Options);
        context.JobIndices.Add(new JobIndex
        {
            JobId = id, OrgSlug = UserSlotsEnv.Org, DsSlug = UserSlotsEnv.Ds, UserId = UserSlotsEnv.User,
            ToolId = toolId, ToolVersion = "1", CurrentState = "Failed", CreatedAtUtc = DateTime.UtcNow,
            LastStateChangeUtc = DateTime.UtcNow.AddMinutes(-1), WriteRecordJson = writeRecordJson
        });
        context.SaveChanges();
        return id;
    }

    private static readonly string CommittedRecord = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson();

    private TaskWriteRecord? RecordOf(string id) => TaskWriteRecord.Parse(_env.Row(id)!.WriteRecordJson);

    [Test]
    public async Task TheRetryOfATaskThatDeletesSources_AsksForTheRightToDeleteAgain_AndIsRefusedWithoutIt()
    {
        var id = FailedArchiveTask(["a.zip"]);
        _access.Setup(a => a.ResolveAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, PermissionMatrix.EntryDelete, null,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ForbiddenException("no"));

        await Should.ThrowAsync<ForbiddenException>(() => _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id));

        _env.HangfireState(id).ShouldBe("Failed", "nothing was queued");
        _runner.Verify(r => r.CheckSubmitAsync(It.IsAny<HeavyTaskSubmitRequest>(),
            It.IsAny<Func<HeavyTaskAdmission, CancellationToken, Task<string>>>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task TheRetryOfATaskThatDeletesSources_IsAccepted_ForAUserWhoMayDelete()
    {
        var id = FailedArchiveTask(["a.zip"]);
        _access.Setup(a => a.ResolveAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, PermissionMatrix.EntryDelete, null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatasetAccess(new Dataset { Slug = UserSlotsEnv.Ds }, () => Mock.Of<IDDB>()));

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id)).ShouldBeTrue();

        _env.HangfireState(id).ShouldBe("Enqueued");
        _access.Verify(a => a.ResolveAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, PermissionMatrix.EntryDelete, null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task TheRetryOfATaskThatDeletesNothing_NeedsNoRightToDelete()
    {
        var id = FailedArchiveTask([]);

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id)).ShouldBeTrue();

        _access.Verify(a => a.ResolveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PermissionAction>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---------------------------------------------------------------- a task that committed its result

    // A rescan that failed after its scan was committed (the rebuilds could not be queued) runs again: its run scans
    // again, and its record starts open, so that the queued task can be cancelled until its new scan commits
    [Test]
    public async Task TheRetryOfARescanThatFailedAfterItsCommit_RunsItAgain_WithAnOpenRecord()
    {
        var id = FailedHeavyTask(HeavyToolIds.RescanIndex, new { }, CommittedRecord);

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id)).ShouldBeTrue();

        _env.HangfireState(id).ShouldBe("Enqueued");
        RecordOf(id)!.State.ShouldBe(TaskWriteState.Open);
        _runner.Verify(r => r.CheckSubmitAsync(It.Is<HeavyTaskSubmitRequest>(q => q.ToolId == HeavyToolIds.RescanIndex),
            It.IsAny<Func<HeavyTaskAdmission, CancellationToken, Task<string>>>(), id, It.IsAny<CancellationToken>()),
            Times.Once, "the submit checks of the tool still run");
    }

    [Test]
    public async Task TheRetryOfARescanThatFailedAfterItsCommit_WhenTheUserHasNoFreeSlot_WaitsForOne()
    {
        var (failed, _) = FullWithAFailedTask();
        using (var context = new RegistryContext(_env.Db.Options))
        {
            var row = context.JobIndices.Single(j => j.JobId == failed);
            row.ToolId = HeavyToolIds.RescanIndex;
            row.WriteRecordJson = CommittedRecord;
            context.SaveChanges();
        }

        (await _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, failed)).ShouldBeTrue();

        _env.RowState(failed).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3, "the retry takes no slot beyond the limit");
    }

    // The exception is the declaration of the tool, not the commit: a tool that adds files keeps its output
    [Test]
    public async Task TheRetryOfATaskThatAddsFiles_AfterItsCommit_IsStillRefused()
    {
        var id = FailedArchiveTask([], CommittedRecord);

        var ex = await Should.ThrowAsync<ConflictException>(() => _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id));

        ex.Message.ShouldBe(TaskRetry.CommittedMessage);
        _env.HangfireState(id).ShouldBe("Failed");
        RecordOf(id)!.State.ShouldBe(TaskWriteState.Committed);
    }

    // A tool that runs again after its commit is still asked for the right to delete what it deletes
    [Test]
    public async Task TheRetryOfATaskThatRunsAgainAfterItsCommit_StillAsksForTheRightToDelete()
    {
        _rescan.Setup(t => t.SourcesDeletedAfterCommit(It.IsAny<HeavyToolRequest>())).Returns(["a.zip"]);
        var id = FailedHeavyTask(HeavyToolIds.RescanIndex, new { }, CommittedRecord);
        _access.Setup(a => a.ResolveAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, PermissionMatrix.EntryDelete, null,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ForbiddenException("no"));

        await Should.ThrowAsync<ForbiddenException>(() => _retry.RetryAsync(UserSlotsEnv.Org, UserSlotsEnv.Ds, id));

        _env.HangfireState(id).ShouldBe("Failed", "nothing was queued");
        RecordOf(id)!.State.ShouldBe(TaskWriteState.Committed);
    }

    [Test]
    public void TheActionsOfAFailedCommittedTask_OfferRetry_OnlyForAToolThatRunsAgainAfterItsCommit()
    {
        var caller = new TaskCaller(UserSlotsEnv.User, true, true, null,
            new System.Collections.Generic.HashSet<string> { HeavyToolIds.RescanIndex });

        caller.ActionsOn("Failed", UserSlotsEnv.User, committed: true, HeavyToolIds.RescanIndex)
            .ShouldBe([TaskActions.ViewLog, TaskActions.Retry, TaskActions.Delete]);
        caller.ActionsOn("Failed", UserSlotsEnv.User, committed: true, "archive-extract")
            .ShouldBe([TaskActions.ViewLog, TaskActions.Delete]);
        // Running after its commit, it is not cancelled, whatever the tool
        caller.ActionsOn("Processing", UserSlotsEnv.User, committed: true, HeavyToolIds.RescanIndex)
            .ShouldBe([TaskActions.ViewLog]);
    }
}
