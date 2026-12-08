using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The paths of a slot that no state change of the job store carries (a job the store lost, a recovery that cancels
/// an Indexing job) call the release themselves, and the start of a host starts the tasks that waited for a slot
/// while no host ran. The job store and the job index outlive the services here, as a persistent store does across a
/// restart.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserSlotsRestartTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public class UserSlotsRestartTests
{
    private UserSlotsEnv _env = null!;

    [SetUp]
    public void SetUp() => _env = new UserSlotsEnv();

    [TearDown]
    public void TearDown() => _env.Dispose();

    private JobIndexQuery NewQuery() => new(new RegistryContext(_env.Db.Options));

    private JobIndexWriter NewWriter() =>
        new(new RegistryContext(_env.Db.Options), NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>());

    // A task ends while no host runs: the job store and the job index change, no filter sees it
    private void EndWhileTheHostsAreDown(string jobId)
    {
        var client = new BackgroundJobClient(_env.Storage, new JobFilterCollection());
        client.ChangeState(jobId, new WorkerState(), EnqueuedState.StateName).ShouldBeTrue();
        client.ChangeState(jobId, new SucceededState(null, 0, 0), ProcessingState.StateName).ShouldBeTrue();
        NewWriter().UpdateStateAsync(jobId, "Succeeded", DateTime.UtcNow).GetAwaiter().GetResult();
    }

    private UserSlotsStartupTask BootTask(UserSlotsEnv env) =>
        new(new JobIndexQuery(new RegistryContext(_env.Db.Options)), env.Slots, Sweep(env.Slots, env.Storage),
            NullLogger<UserSlotsStartupTask>.Instance);

    // ---------------------------------------------------------------- the start of a host

    [Test]
    public async Task AWaitingTask_SurvivesARestartInItsState_AndStartsAtBootWhenASlotIsFree()
    {
        var ids = _env.Submit(5);
        EndWhileTheHostsAreDown(ids[0]);
        EndWhileTheHostsAreDown(ids[1]);
        _env.RowState(ids[3]).ShouldBe("Waiting");

        // The services are built again over the same job store and job index
        using var restarted = new UserSlotsEnv(storage: _env.Storage, db: _env.Db);
        restarted.HangfireState(ids[3]).ShouldBe(WaitingState.StateName, "a waiting job is still waiting after the restart");
        restarted.HangfireState(ids[4]).ShouldBe(WaitingState.StateName);
        restarted.Waiting().ShouldBe(2);

        await BootTask(restarted).ExecuteAsync(CancellationToken.None);

        // Two slots are free: the two waiting tasks start, oldest first, and each starts once
        restarted.RowState(ids[3]).ShouldBe("Enqueued");
        restarted.HangfireState(ids[3]).ShouldBe("Enqueued");
        restarted.RowState(ids[4]).ShouldBe("Enqueued");
        restarted.Occupied().ShouldBe(3);
        restarted.Waiting().ShouldBe(0);
        restarted.Entered(ids[3], "Enqueued").ShouldBe(1);
        restarted.SlotsLog.Entries.Count(e => e.Message.Contains("starts after waiting")).ShouldBe(2);

        // A second start of a host finds nothing to do
        await BootTask(restarted).ExecuteAsync(CancellationToken.None);
        restarted.Entered(ids[3], "Enqueued").ShouldBe(1);
    }

    [Test]
    public async Task TheBoot_StartsNoTaskWhileTheUserHasNoFreeSlot()
    {
        var ids = _env.Submit(4);
        using var restarted = new UserSlotsEnv(storage: _env.Storage, db: _env.Db);

        await BootTask(restarted).ExecuteAsync(CancellationToken.None);

        restarted.RowState(ids[3]).ShouldBe("Waiting");
        restarted.Entered(ids[3], "Enqueued").ShouldBe(0);
    }

    [Test]
    public async Task TheBoot_StartsTheWaitingTasksOfEveryUser_AndALockThatStaysBusyForOneDoesNotStopTheOthers()
    {
        var first = _env.Submit(4, "user-a");
        var second = _env.Submit(4, "user-b");
        EndWhileTheHostsAreDown(first[0]);
        EndWhileTheHostsAreDown(second[0]);
        using var restarted = new UserSlotsEnv(storage: _env.Storage, db: _env.Db);
        var log = new CapturingLogger<UserSlotsStartupTask>();

        // The slots of user-a cannot be taken: the boot logs the error and goes on with user-b
        var busy = new Mock<IUserTaskSlots>();
        busy.Setup(s => s.ReleaseAsync("user-a", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Registry.Web.Exceptions.TransientException("busy"));
        busy.Setup(s => s.ReleaseAsync("user-b", It.IsAny<CancellationToken>()))
            .Returns((string user, CancellationToken ct) => restarted.Slots.ReleaseAsync(user, ct));
        await new UserSlotsStartupTask(NewQuery(), busy.Object, Sweep(busy.Object), log).ExecuteAsync(CancellationToken.None);

        restarted.RowState(second[3]).ShouldBe("Enqueued");
        restarted.RowState(first[3]).ShouldBe("Waiting");
        log.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Message.Contains("user-a"));

        // The next start of a host takes the slots
        await BootTask(restarted).ExecuteAsync(CancellationToken.None);
        restarted.RowState(first[3]).ShouldBe("Enqueued");
    }

    // ---------------------------------------------------------------- the sweep of lost jobs

    private JobIndexSyncService Sweep(IUserTaskSlots? slots = null, JobStorage? storage = null) =>
        new(NewQuery(), NewWriter(), storage ?? _env.Storage, NullLogger<JobIndexSyncService>.Instance, null, slots);

    private static readonly DateTime FarFuture = DateTime.UtcNow.AddHours(1);

    [Test]
    public async Task TheSweep_NeverClosesAWaitingTask_WhoseJobIsInTheStorage()
    {
        var ids = _env.Submit(4);

        (await Sweep().CloseLostAsync(FarFuture)).ShouldBe(0);

        _env.RowState(ids[3]).ShouldBe("Waiting");
        _env.HangfireState(ids[3]).ShouldBe(WaitingState.StateName);
    }

    [Test]
    public async Task TheSweep_ClosesAWaitingRow_WhoseJobIsGone_AsItClosesAnyUnfinishedTask()
    {
        SeedRowWithoutJob("gone-waiting", "Waiting");
        SeedRowWithoutJob("gone-enqueued", "Enqueued");
        var slots = new Mock<IUserTaskSlots>();

        (await Sweep(slots.Object).CloseLostAsync(FarFuture)).ShouldBe(2);

        _env.RowState("gone-waiting").ShouldBe("Deleted");
        _env.Row("gone-waiting")!.DeletedAtUtc.ShouldNotBeNull();
        _env.RowState("gone-enqueued").ShouldBe("Deleted");
        // The one that waited held no slot and frees none; the other one did
        slots.Verify(s => s.ReleaseForTaskAsync("gone-waiting", It.IsAny<CancellationToken>()), Times.Never);
        slots.Verify(s => s.ReleaseForTaskAsync("gone-enqueued", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task TheSweep_ThatEndsALostTask_StartsTheWaitingTaskOfItsUser()
    {
        // Three tasks whose jobs the storage lost hold the slots; the fourth waits
        foreach (var id in new[] { "lost-1", "lost-2", "lost-3" })
            SeedRowWithoutJob(id, "Processing");
        var waiting = _env.Submit();
        _env.RowState(waiting).ShouldBe("Waiting");

        (await Sweep(_env.Slots).CloseLostAsync(FarFuture)).ShouldBe(3);

        _env.RowState(waiting).ShouldBe("Enqueued");
        _env.HangfireState(waiting).ShouldBe("Enqueued");
    }

    [Test]
    public async Task TheSync_ThatFindsAnEndedTaskStillIndexing_StartsTheWaitingTaskOfItsUser()
    {
        var ids = _env.Submit(4);
        // The task ended, and its row could not be written: it still says Indexing
        EndWhileTheHostsAreDown(ids[0]);
        await NewWriter().UpdateStateAsync(ids[0], "Indexing", DateTime.UtcNow);
        _env.RowState(ids[3]).ShouldBe("Waiting");

        var result = await Sweep(_env.Slots).SyncAsync();

        result.Updated.ShouldBe(1);
        _env.RowState(ids[0]).ShouldBe("Succeeded");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
    }

    // ---------------------------------------------------------------- an end the job index never received

    // The task ends in the job store, and the write of the index filter fails (it logs and swallows the failure): its
    // row stays in the slot state it had
    private void EndWithoutTheIndex(string jobId)
    {
        var client = new BackgroundJobClient(_env.Storage, new JobFilterCollection());
        client.ChangeState(jobId, new SucceededState(null, 0, 0), ProcessingState.StateName).ShouldBeTrue();
    }

    [Test]
    public async Task TheSync_ThatFindsAnEndedTaskStillHoldingASlot_FreesIt_AndTheWaitingTaskStarts()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        EndWithoutTheIndex(ids[0]);
        _env.RowState(ids[0]).ShouldBe("Processing");
        _env.RowState(ids[3]).ShouldBe("Waiting");

        var result = await Sweep(_env.Slots).SyncAsync();

        result.Freed.ShouldBe(1);
        _env.RowState(ids[0]).ShouldBe("Succeeded");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
        _env.Occupied().ShouldBe(3);

        // A second pass finds nothing more to do
        (await Sweep(_env.Slots).SyncAsync()).Freed.ShouldBe(0);
        _env.Entered(ids[3], "Enqueued").ShouldBe(1);
    }

    [Test]
    public async Task TheBoot_FreesTheSlotOfAnEndedTaskTheIndexStillHolds_AndStartsTheWaitingTask()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        EndWithoutTheIndex(ids[0]);
        using var restarted = new UserSlotsEnv(storage: _env.Storage, db: _env.Db);

        await BootTask(restarted).ExecuteAsync(CancellationToken.None);

        restarted.RowState(ids[0]).ShouldBe("Succeeded");
        restarted.RowState(ids[3]).ShouldBe("Enqueued");
        restarted.Entered(ids[3], "Enqueued").ShouldBe(1);
    }

    /// <summary>
    /// Only an ended job frees its slot: a row still in a slot state with its job running, a row whose job the store
    /// does not have (the sweep of lost jobs ends those) and a row written after the state of its job (the state filter
    /// writes the row before the job store commits) are left as they are.
    /// </summary>
    [Test]
    public async Task TheSync_LeavesTheRowsOfRunningTasks_OfLostJobs_AndRowsAheadOfTheirJob()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        SeedRowWithoutJob("lost", "Processing");
        // The job ended before its row was written by a newer change (a retry the filter has written, not committed yet)
        EndWithoutTheIndex(ids[0]);
        using (var context = new RegistryContext(_env.Db.Options))
        {
            var row = context.JobIndices.Single(j => j.JobId == ids[0]);
            row.LastStateChangeUtc = DateTime.UtcNow.AddMinutes(5);
            context.SaveChanges();
        }

        (await Sweep(_env.Slots).SyncAsync()).Freed.ShouldBe(0);

        _env.RowState(ids[0]).ShouldBe("Processing");
        _env.RowState(ids[1]).ShouldBe("Enqueued");
        _env.RowState("lost").ShouldBe("Processing");
        _env.RowState(ids[3]).ShouldBe("Waiting");
    }

    /// <summary>
    /// The row and the state of its job are compared at the precision they keep (both below a second): a row whose last
    /// change came right before its job ended, in the same second, is behind its job and is reconciled.
    /// </summary>
    [Test]
    public async Task ARowChangedLessThanOneSecondBeforeItsJobEnded_IsStillReconciled()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        // The last change of the row, by the clock of the host, right before the job ends in the same second
        var changed = DateTime.UtcNow;
        EndWithoutTheIndex(ids[0]);
        using (var context = new RegistryContext(_env.Db.Options))
        {
            context.JobIndices.Single(j => j.JobId == ids[0]).LastStateChangeUtc = changed;
            context.SaveChanges();
        }

        (await Sweep(_env.Slots).SyncAsync()).Freed.ShouldBe(1);

        _env.RowState(ids[0]).ShouldBe("Succeeded");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
    }

    private void SeedRowWithoutJob(string jobId, string state, string user = UserSlotsEnv.User)
    {
        using var context = new RegistryContext(_env.Db.Options);
        context.JobIndices.Add(new JobIndex
        {
            JobId = jobId, OrgSlug = UserSlotsEnv.Org, DsSlug = UserSlotsEnv.Ds, UserId = user, ToolId = "raster-export",
            ToolVersion = "1", CurrentState = state, CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
            LastStateChangeUtc = DateTime.UtcNow.AddMinutes(-10)
        });
        context.SaveChanges();
    }

    // ---------------------------------------------------------------- the cancel of a task whose job is gone

    [Test]
    public async Task TheCancelOfATaskWhoseJobIsGone_StartsTheWaitingTaskOfItsUser()
    {
        foreach (var id in new[] { "lost-1", "lost-2", "lost-3" })
            SeedRowWithoutJob(id, "Processing");
        var waiting = _env.Submit();
        _env.RowState(waiting).ShouldBe("Waiting");

        var canceller = Canceller(out _);
        (await canceller.EndAsync("lost-1", UserSlotsEnv.Org, UserSlotsEnv.Ds)).ShouldBeTrue();

        _env.RowState("lost-1").ShouldBe("Deleted");
        _env.RowState(waiting).ShouldBe("Enqueued");
    }

    [Test]
    public async Task TheCancelOfAWaitingTask_DeletesItAtOnce_ItNeverStarts_AndFreesNoSlot()
    {
        var ids = _env.Submit(5);
        var canceller = Canceller(out var rollback);

        (await canceller.EndAsync(ids[3], UserSlotsEnv.Org, UserSlotsEnv.Ds)).ShouldBeTrue();

        _env.RowState(ids[3]).ShouldBe("Deleted");
        _env.HangfireState(ids[3]).ShouldBe("Deleted");
        _env.Row(ids[3])!.DeletedAtUtc.ShouldNotBeNull();
        rollback.Verify(r => r.RollBackAsync(ids[3], null, It.IsAny<CancellationToken>()), Times.Once);
        // It held no slot: nothing else starts, and the other waiting task still waits
        _env.RowState(ids[4]).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3);

        // When a slot frees, the next task starts, not the cancelled one
        _env.Run(ids[0]);
        _env.RowState(ids[4]).ShouldBe("Enqueued");
        _env.RowState(ids[3]).ShouldBe("Deleted");
        _env.Entered(ids[3], "Enqueued").ShouldBe(0);
        _env.Entered(ids[3], "Processing").ShouldBe(0);
    }

    [Test]
    public async Task TheCancelOfARunningTask_StartsTheWaitingTask()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);
        var canceller = Canceller(out _);

        (await canceller.EndAsync(ids[0], UserSlotsEnv.Org, UserSlotsEnv.Ds)).ShouldBeTrue();

        _env.RowState(ids[0]).ShouldBe("Deleted");
        _env.RowState(ids[3]).ShouldBe("Enqueued");
    }

    private TaskCanceller Canceller(out Mock<ITaskRollback> rollback)
    {
        rollback = new Mock<ITaskRollback>();
        return new TaskCanceller(new BackgroundJobsProcessor(_env.Client, _env.Enqueuer, _env.Storage), NewWriter(),
            Mock.Of<ITaskWriteRecordStore>(), rollback.Object, NullLogger<TaskCanceller>.Instance, _env.Slots);
    }

    // ---------------------------------------------------------------- the recovery of a publication

    private IndexedJobPublicationRecoveryService Recovery(FakeTime time, IUserTaskSlots slots) =>
        new(NewWriter(), NullLogger<IndexedJobPublicationRecoveryService>.Instance, _env.Storage, time, slots);

    private string InterruptedPublication(FakeTime time, string user = UserSlotsEnv.User)
    {
        var record = IndexedJobPublicationRecord.ForImmediate(UserSlotsEnv.Payload(user), time.Now - TimeSpan.FromMinutes(3),
            "tasks");
        return _env.Client.Create(PublicationEnv.NewJob(), new IndexingState(record));
    }

    [Test]
    public async Task ARecoveredPublication_OfATaskOfAUserWithNoFreeSlot_IsPublishedAsWaiting()
    {
        _env.Submit(3);
        var time = new FakeTime(FakeTime.CeilMinute(DateTime.UtcNow.AddMinutes(10)));
        var id = InterruptedPublication(time);

        var summary = await Recovery(time, _env.Slots).RunPassAsync(_env.Storage, _env.Client, default);

        summary.Published.ShouldBe(1);
        _env.HangfireState(id).ShouldBe(WaitingState.StateName);
        _env.RowState(id).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3);
    }

    [Test]
    public async Task ARecoveredPublication_OfATaskOfAUserWithAFreeSlot_IsPublishedAsEnqueued()
    {
        _env.Submit(2);
        var time = new FakeTime(FakeTime.CeilMinute(DateTime.UtcNow.AddMinutes(10)));
        var id = InterruptedPublication(time);

        await Recovery(time, _env.Slots).RunPassAsync(_env.Storage, _env.Client, default);

        _env.HangfireState(id).ShouldBe("Enqueued");
        _env.RowState(id).ShouldBe("Enqueued");
    }

    [Test]
    public async Task ARecoveredPublication_WithoutSlots_IsPublishedAsBefore()
    {
        _env.Submit(3);
        var time = new FakeTime(FakeTime.CeilMinute(DateTime.UtcNow.AddMinutes(10)));
        var id = InterruptedPublication(time);
        var service = new IndexedJobPublicationRecoveryService(NewWriter(),
            NullLogger<IndexedJobPublicationRecoveryService>.Instance, _env.Storage, time);

        await service.RunPassAsync(_env.Storage, _env.Client, default);

        _env.HangfireState(id).ShouldBe("Enqueued", "a host without the slots publishes straight to Enqueued");
    }

    [Test]
    public async Task ARecoveryThatCancelsAnIndexingJob_ThatHeldASlot_StartsTheWaitingTaskOfItsUser()
    {
        var time = new FakeTime(FakeTime.CeilMinute(DateTime.UtcNow.AddMinutes(10)));
        var id = _env.Client.Create(PublicationEnv.NewJob(), new RawIndexingState(null));
        var slots = new Mock<IUserTaskSlots>();

        var summary = await Recovery(time, slots.Object).RunPassAsync(_env.Storage, _env.Client, default);

        summary.Cancelled.ShouldBe(1);
        slots.Verify(s => s.ReleaseForTaskAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }
}
