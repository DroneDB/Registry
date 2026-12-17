using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A task that waits for a slot of its user names its dataset by the slugs it was submitted with, as a queued task does:
/// the cleanup of a deleted dataset stops it with the others, before the stop of a running task of the same user frees
/// a slot that would start it. It never starts, and no job is left waiting in the job store without its row. The waiting
/// tasks of the user on other datasets start in the slots that free.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~WaitingTaskDatasetDeleteTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public class WaitingTaskDatasetDeleteTests
{
    private const string Other = "other";
    private static readonly Guid DeletedRef = Guid.Parse("dddddddd-0000-0000-0000-000000000001");

    private UserSlotsEnv _env = null!;

    [SetUp]
    public void SetUp() => _env = new UserSlotsEnv();

    [TearDown]
    public void TearDown() => _env.Dispose();

    [Test]
    public async Task TheCleanupOfADeletedDataset_StopsItsWaitingTasks_BeforeTheRunningOnes_SoTheyNeverStart()
    {
        var running = _env.Submit(ds: UserSlotsEnv.Ds);
        var queued = _env.Submit(ds: UserSlotsEnv.Ds);
        var elsewhere = _env.Submit(ds: Other);
        var waiting = _env.Submit(ds: UserSlotsEnv.Ds);
        var waitingElsewhere = _env.Submit(ds: Other);
        _env.Process(running);
        _env.RowState(waiting).ShouldBe("Waiting");
        _env.RowState(waitingElsewhere).ShouldBe("Waiting");

        // The dataset is deleted: its rows move to its tombstone, and its cleanup runs
        var tombstone = SlugKeyedRows.TombstoneSlug(DeletedRef);
        await using (var context = new RegistryContext(_env.Db.Options))
            await context.JobIndices.Where(j => j.DsSlug == UserSlotsEnv.Ds)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DsSlug, tombstone));
        var ddb = new Mock<IDdbManager>();
        await using (var context = new RegistryContext(_env.Db.Options))
            await Cleanup(context, ddb.Object).CleanupDeletedAsync(UserSlotsEnv.Org, DeletedRef);

        // The task that waited on the deleted dataset never started, and its job is not left waiting without a row
        _env.HangfireState(waiting).ShouldBe("Deleted");
        _env.Entered(waiting, "Enqueued").ShouldBe(0, "a waiting task of a deleted dataset never starts");
        _env.Row(waiting).ShouldBeNull();
        _env.HangfireState(running).ShouldBe("Deleted");
        _env.HangfireState(queued).ShouldBe("Deleted");

        // The slots that freed go to the waiting task of the user on another dataset
        _env.RowState(waitingElsewhere).ShouldBe("Enqueued");
        _env.RowState(elsewhere).ShouldBe("Enqueued");
        ddb.Verify(m => m.Delete(UserSlotsEnv.Org, DeletedRef), Times.Once);
    }

    private DatasetCleanupService Cleanup(RegistryContext context, IDdbManager ddb)
    {
        var writer = new JobIndexWriter(context, NullLogger<JobIndexWriter>.Instance,
            Mock.Of<Services.Caching.IRecordCache>());
        var canceller = new TaskCanceller(new BackgroundJobsProcessor(_env.Client, _env.Enqueuer, _env.Storage), writer,
            Mock.Of<ITaskWriteRecordStore>(), Mock.Of<ITaskRollback>(), NullLogger<TaskCanceller>.Instance, _env.Slots);
        return new DatasetCleanupService(context, ddb, canceller, new FakeLiveJobServers(),
            NullLogger<DatasetCleanupService>.Instance);
    }
}
