using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The slots of a user (<c>MaxConcurrentTasksPerUser</c>) on the real parts: Hangfire's InMemory storage, the job index
/// on SQLite, the state filters of the host and the enqueuer that publishes a task. A task submitted when the user holds
/// every slot waits, and the end of a task of the user is the only thing that starts it.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserTaskSlotsTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public class UserTaskSlotsTests
{
    private UserSlotsEnv _env = null!;

    [SetUp]
    public void SetUp() => _env = new UserSlotsEnv();

    [TearDown]
    public void TearDown() => _env.Dispose();

    [Test]
    public void TheTaskAfterTheLimit_IsAccepted_AndWaits()
    {
        var ids = _env.Submit(4);

        ids.Distinct().Count().ShouldBe(4);
        foreach (var id in ids[..3])
        {
            _env.RowState(id).ShouldBe("Enqueued");
            _env.HangfireState(id).ShouldBe("Enqueued");
        }

        // The id the submit returned is the id of the waiting job and of its row
        _env.RowState(ids[3]).ShouldBe("Waiting");
        _env.HangfireState(ids[3]).ShouldBe(WaitingState.StateName);
        _env.Occupied().ShouldBe(3);
        _env.Waiting().ShouldBe(1);
    }

    [Test]
    public void TheEndOfATask_StartsTheOldestWaiting_AndNoOtherOne()
    {
        var ids = _env.Submit(5);
        _env.InState("Waiting").ShouldBe(ids[3..]);

        _env.Run(ids[0]);

        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
        _env.RowState(ids[4]).ShouldBe("Waiting");
        _env.HangfireState(ids[4]).ShouldBe(WaitingState.StateName);

        _env.Run(ids[1]);

        _env.RowState(ids[4]).ShouldBe("Enqueued");
        _env.Occupied().ShouldBe(3);
        _env.Waiting().ShouldBe(0);
    }

    // ---------------------------------------------------------------- who is governed

    [Test]
    public void Builds_AndOtherUsers_AreNeitherCountedNorHeld()
    {
        var own = _env.Submit(3);

        // A build of the same user, a task of another user and a job of the automatic build service take no slot of the
        // user and wait for none
        var build = _env.Submit(tool: "build");
        var other = _env.Submit(user: "user-2");
        var auto = _env.Submit(user: MagicStrings.AutoBuildServiceUserId);
        var system = _env.Enqueuer.Enqueue<Registry.Web.Services.Jobs.HealthCheckJob>(j => j.Ping(null),
            new Registry.Web.Models.IndexPayload("org", "ds", null, null, "tasks", null, "raster-export", "1"));
        var next = _env.Submit();

        foreach (var id in own.Concat([build, other, auto, system]))
            _env.RowState(id).ShouldBe("Enqueued", $"task {id}");
        _env.RowState(next).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3);
        _env.Occupied("user-2").ShouldBe(1);
    }

    [Test]
    public void TheEndOfABuild_StartsNoWaitingTask()
    {
        var tasks = _env.Submit(4);
        var build = _env.Submit(tool: "build");
        _env.Process(build);
        _env.Succeed(build);

        _env.RowState(tasks[3]).ShouldBe("Waiting");
    }

    [Test]
    public void TheEndOfATaskOfAnotherUser_StartsNoWaitingTask()
    {
        var tasks = _env.Submit(4);
        var other = _env.Submit(user: "user-2");
        _env.Run(other);

        _env.RowState(tasks[3]).ShouldBe("Waiting");
    }

    [Test]
    public void TheLimit_IsTheSetting()
    {
        using var small = new UserSlotsEnv(limit: 1);
        var ids = small.Submit(3);

        small.RowState(ids[0]).ShouldBe("Enqueued");
        small.RowState(ids[1]).ShouldBe("Waiting");
        small.RowState(ids[2]).ShouldBe("Waiting");
    }

    // ---------------------------------------------------------------- the logs

    [Test]
    public void ATaskThatWaits_AndOneThatStarts_AreLoggedWithItsIdItsUserAndTheRunningCount()
    {
        var ids = _env.Submit(4);
        var waits = _env.SlotsLog.Entries.Single(e => e.Level == LogLevel.Information && e.Message.Contains(ids[3]));
        waits.Message.ShouldContain(UserSlotsEnv.User);
        waits.Message.ShouldContain("3 running tasks");
        _env.SlotsLog.Entries.Count(e => e.Message.Contains("waits")).ShouldBe(1);

        _env.Run(ids[0]);

        var starts = _env.SlotsLog.Entries.Single(e => e.Level == LogLevel.Information && e.Message.Contains("starts"));
        starts.Message.ShouldContain(ids[3]);
        starts.Message.ShouldContain(UserSlotsEnv.User);
        starts.Message.ShouldContain("2 running tasks");
    }

    // ---------------------------------------------------------------- the filter

    [TestCase("Enqueued", "Succeeded", true)]
    [TestCase("Processing", "Succeeded", true)]
    [TestCase("Processing", "Failed", true)]
    [TestCase("Processing", "Deleted", true)]
    [TestCase("Indexing", "Deleted", true)]
    [TestCase("Scheduled", "Deleted", true)]
    [TestCase("Waiting", "Deleted", false)]
    [TestCase("Failed", "Deleted", false)]
    [TestCase("Succeeded", "Deleted", false)]
    [TestCase("Processing", "Scheduled", false)]
    [TestCase("Processing", "Enqueued", false)]
    [TestCase("Waiting", "Enqueued", false)]
    [TestCase("Indexing", "Waiting", false)]
    [TestCase(null, "Succeeded", false)]
    public void ATaskLeavesASlot_WhenItEndsOutOfOneOfTheSlotStates(string? from, string to, bool expected)
    {
        IState state = to switch
        {
            "Succeeded" => new SucceededState(null, 0, 0),
            "Failed" => new FailedState(new InvalidOperationException("boom")),
            "Deleted" => new DeletedState(),
            "Scheduled" => new ScheduledState(DateTime.UtcNow.AddMinutes(1)),
            "Waiting" => new WaitingState(),
            _ => new EnqueuedState()
        };

        Registry.Web.Filters.UserSlotReleaseFilter.LeavesASlot(from, state).ShouldBe(expected);
    }

    // ---------------------------------------------------------------- concurrent submits

    // The tasks whose rows are Indexing already are slots too: five submits that publish at once never put more than
    // the limit outside Waiting, whichever of them the lock lets in first
    [Test]
    public async Task FiveSubmitsThatPublishAtOnce_WhileTheirRowsAreStillIndexing_TakeNoMoreThanTheLimit()
    {
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var record = IndexedJobPublicationRecord.ForImmediate(UserSlotsEnv.Payload(), DateTime.UtcNow, "tasks");
            var id = _env.Client.Create(PublicationEnv.NewJob(), new IndexingState(record));
            using var scope = _env.Scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IJobIndexWriter>()
                .PrepareForPublicationAsync(id, record.Payload, record.CreatedAtUtc, "m");
            ids.Add(id);
        }

        _env.InState("Indexing").Length.ShouldBe(5);

        var peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                peak = Math.Max(peak, _env.Published());
        });

        await Task.WhenAll(ids.Select(id => Task.Run(async () =>
        {
            using var scope = _env.Scopes.CreateScope();
            var record = IndexedJobPublicationRecord.TryParse(StateDataOf(id)).Record!;
            var result = await IndexedJobPublication.PublishAsync(id, record, _env.Storage, _env.Client,
                scope.ServiceProvider.GetRequiredService<IJobIndexWriter>(), "m", NullLogger.Instance, _env.Slots);
            result.Outcome.ShouldBe(IndexedJobPublicationOutcome.Published);
        })));
        await stop.CancelAsync();
        await sampler;

        peak.ShouldBeLessThanOrEqualTo(3);
        _env.Published().ShouldBe(3);
        _env.Waiting().ShouldBe(2);
        _env.InState("Indexing").ShouldBeEmpty();
    }

    [Test]
    public async Task EightSubmitsFromEightThreads_TakeNoMoreThanTheLimit()
    {
        var peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                peak = Math.Max(peak, _env.Published());
                await Task.Yield();
            }
        });

        using var start = new ManualResetEventSlim();
        var submits = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return _env.Submit();
        })).ToArray();
        start.Set();
        var ids = await Task.WhenAll(submits);
        await stop.CancelAsync();
        await sampler;

        ids.Distinct().Count().ShouldBe(8);
        peak.ShouldBeLessThanOrEqualTo(3);
        _env.Published().ShouldBe(3);
        _env.Waiting().ShouldBe(5);
        foreach (var id in ids)
            _env.HangfireState(id).ShouldBe(_env.RowState(id), $"the job store and the job index agree on {id}");
    }

    private System.Collections.Generic.IDictionary<string, string>? StateDataOf(string jobId)
    {
        using var connection = _env.Storage.GetConnection();
        return connection.GetStateData(jobId)?.Data;
    }

    // ---------------------------------------------------------------- the ends

    // Three tasks end at the same moment while five wait: exactly three start (each waiting one at most once), and the
    // slots never hold more than three tasks, whatever the order the ends and the starts interleave in
    [Test]
    public async Task ThreeEndsAtOnce_WithFiveWaiting_StartThreeOnce_AndNeverExceedTheLimit()
    {
        for (var round = 0; round < 5; round++)
        {
            using var env = new UserSlotsEnv();
            var ids = env.Submit(8);
            var running = ids[..3];
            foreach (var id in running)
                env.Process(id);
            var waiting = ids[3..];

            var peak = 0;
            using var stop = new CancellationTokenSource();
            var sampler = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                    peak = Math.Max(peak, env.Published());
            });

            using var go = new ManualResetEventSlim();
            var ends = running.Select(id => Task.Run(() =>
            {
                go.Wait();
                env.Succeed(id);
            })).ToArray();
            go.Set();
            await Task.WhenAll(ends);
            await stop.CancelAsync();
            await sampler;

            peak.ShouldBeLessThanOrEqualTo(3, $"round {round}");
            env.InState("Enqueued").ShouldBe(waiting[..3], $"round {round}: the oldest three start, in order");
            env.InState("Waiting").ShouldBe(waiting[3..], $"round {round}");
            foreach (var id in waiting[..3])
                env.Entered(id, "Enqueued").ShouldBe(1, $"round {round}: {id} starts once");
            foreach (var id in waiting[3..])
                env.Entered(id, "Enqueued").ShouldBe(0, $"round {round}: {id} still waits");
        }
    }

    [Test]
    public async Task EndsAndSubmitsAtOnce_NeverExceedTheLimit_AndLeaveNoSlotFreeWhileATaskWaits()
    {
        var first = _env.Submit(3);
        foreach (var id in first)
            _env.Process(id);

        var peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                peak = Math.Max(peak, _env.Published());
        });

        using var go = new ManualResetEventSlim();
        var submits = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
        {
            go.Wait();
            return _env.Submit();
        })).ToArray();
        var ends = first.Select(id => Task.Run(() =>
        {
            go.Wait();
            _env.Succeed(id);
        })).ToArray();
        go.Set();
        await Task.WhenAll(ends);
        var ids = await Task.WhenAll(submits);
        await stop.CancelAsync();
        await sampler;

        peak.ShouldBeLessThanOrEqualTo(3);
        // The three ended: of the six submitted, three hold the slots and the others wait, whatever the order. A task
        // never waits while a slot is free
        _env.Occupied().ShouldBe(3);
        _env.Waiting().ShouldBe(3);
        foreach (var id in ids)
            _env.HangfireState(id).ShouldBe(_env.RowState(id));
    }

    // ---------------------------------------------------------------- the lock

    // The release takes the lock of the user like a submit does: while another holder has it, the end waits in its
    // filter, and the waiting task starts once the holder lets go
    [Test]
    public async Task AReleaseWhileTheUserLockIsHeld_WaitsForTheHolder_AndStartsTheTask()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);

        Task end;
        using (_env.Lock.Acquire(UserSlotsEnv.User))
        {
            end = Task.Run(() => _env.Succeed(ids[0]));
            // The end has written its row and waits for the lock in its filter: it does not complete meanwhile
            end.Wait(TimeSpan.FromMilliseconds(500)).ShouldBeFalse("the release waits for the holder");
            _env.RowState(ids[3]).ShouldBe("Waiting");
        }

        await end.WaitAsync(TimeSpan.FromSeconds(10));
        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
    }

    [Test]
    public async Task AReleaseThatCannotTakeTheLock_ThrowsATransientError_AndNothingStarts()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);

        using (_env.Lock.Acquire(UserSlotsEnv.User))
        {
            var ex = await Should.ThrowAsync<Registry.Web.Exceptions.TransientException>(() =>
                Task.Run(() => _env.Slots.ReleaseAsync(UserSlotsEnv.User)));
            ex.Message.ShouldBe(Registry.Web.Services.HeavyTasks.Adapters.UserSlotLock.BusyMessage);
        }

        _env.RowState(ids[3]).ShouldBe("Waiting");

        // The next release finds the slot free, as the end of any task of the user does
        await _env.Slots.ReleaseAsync(UserSlotsEnv.User);
        _env.RowState(ids[3]).ShouldBe("Waiting", "the task of the user still holds its slot: it has not ended");
    }

    [Test]
    public async Task AFilterWhoseReleaseCannotTakeTheLock_LogsAnError_AndTheStateChangeGoesOn()
    {
        var ids = _env.Submit(4);
        _env.Process(ids[0]);

        using (_env.Lock.Acquire(UserSlotsEnv.User))
            await Task.Run(() => _env.Succeed(ids[0]));

        _env.HangfireState(ids[0]).ShouldBe("Succeeded");
        _env.FilterLog.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Message.Contains(ids[0]) &&
                                                  e.Message.Contains("starting the waiting tasks of the user"));
        _env.RowState(ids[3]).ShouldBe("Waiting");

        // The end of the next task of the user starts it
        _env.Run(ids[1]);
        _env.RowState(ids[3]).ShouldBe("Enqueued");
    }

    // ---------------------------------------------------------------- the order of the queue

    // An end can be in the index before its release has the lock of the user. A task submitted then sees a free slot, and
    // the tasks that wait are older: they take the free slots first, and the new task waits behind them
    [Test]
    public async Task ANewSubmit_NeverOvertakesTheWaitingTasks_WhenAnEndIsInTheIndexBeforeItsRelease()
    {
        var ids = _env.Submit(5);
        await EndInTheIndexOnlyAsync(ids[0]);
        _env.Occupied().ShouldBe(2, "a slot is free");

        var added = _env.Submit();

        _env.RowState(ids[3]).ShouldBe("Enqueued", "the oldest waiting task takes the free slot");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
        _env.RowState(ids[4]).ShouldBe("Waiting");
        _env.RowState(added).ShouldBe("Waiting", "the new task waits behind the older ones");
        _env.Occupied().ShouldBe(3);
    }

    [Test]
    public async Task ANewSubmit_TakesTheFreeSlotsThatTheWaitingTasksLeave()
    {
        var ids = _env.Submit(4);
        await EndInTheIndexOnlyAsync(ids[0]);
        await EndInTheIndexOnlyAsync(ids[1]);

        var added = _env.Submit();

        _env.RowState(ids[3]).ShouldBe("Enqueued");
        _env.RowState(added).ShouldBe("Enqueued", "two slots were free and one task waited");
        _env.Waiting().ShouldBe(0);
    }

    private async Task EndInTheIndexOnlyAsync(string jobId)
    {
        using var scope = _env.Scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IJobIndexWriter>().UpdateStateAsync(jobId, "Succeeded", DateTime.UtcNow);
    }

    // ---------------------------------------------------------------- no wake-up without a trigger

    // A holder of the lock of the user is slow; a task of the user ends and its release gives up waiting. The holder
    // ends by starting the waiting tasks into the free slots, so the task starts although nothing else happens
    [Test]
    public async Task AReleaseThatTimesOutWhileAnAdmissionHoldsTheLock_IsMadeByTheAdmission_WhenItEnds()
    {
        var ids = _env.Submit(5);
        _env.Process(ids[0]);

        var added = await PreparedIndexingJobAsync();
        using var arrived = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var holder = new Registry.Web.Services.HeavyTasks.Adapters.UserTaskSlots(
            new GatedClient(_env.Client, added, arrived, go), _env.Scopes,
            Microsoft.Extensions.Options.Options.Create(_env.Settings), _env.Lock,
            new Registry.Web.Test.Support.RecordingLogger<Registry.Web.Services.HeavyTasks.Adapters.UserTaskSlots>());
        var admission = Task.Run(() => holder.AdmitAsync(added, UserSlotsEnv.User, "Indexing", new EnqueuedState("tasks")));
        arrived.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the admission holds the lock of the user");

        // The task ends: its row is written, then its release waits for the lock for longer than the wait and gives up
        await Task.Run(() => _env.Succeed(ids[0]));

        _env.FilterLog.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Message.Contains(ids[0]));
        _env.RowState(ids[3]).ShouldBe("Waiting", "the release gave up");

        go.Set();
        (await admission.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        _env.RowState(ids[3]).ShouldBe("Enqueued", "the admission started it, with no other event");
        _env.HangfireState(ids[3]).ShouldBe("Enqueued");
        _env.RowState(ids[4]).ShouldBe("Waiting");
        _env.RowState(added).ShouldBe("Waiting");
        _env.Occupied().ShouldBe(3);
    }

    private async Task<string> PreparedIndexingJobAsync()
    {
        var record = IndexedJobPublicationRecord.ForImmediate(UserSlotsEnv.Payload(), DateTime.UtcNow, "tasks");
        var id = _env.Client.Create(PublicationEnv.NewJob(), new IndexingState(record));
        using var scope = _env.Scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IJobIndexWriter>()
            .PrepareForPublicationAsync(id, record.Payload, record.CreatedAtUtc, "m");
        return id;
    }

    /// <summary>A client that holds the change of one job until the test lets it go, as a slow holder of the lock does.</summary>
    private sealed class GatedClient(Hangfire.IBackgroundJobClient inner, string gatedJobId, ManualResetEventSlim arrived,
        ManualResetEventSlim go) : Hangfire.IBackgroundJobClient
    {
        public string Create(Hangfire.Common.Job job, IState state) => inner.Create(job, state);

        public bool ChangeState(string jobId, IState state, string expectedState)
        {
            if (jobId == gatedJobId)
            {
                arrived.Set();
                go.Wait();
            }

            return inner.ChangeState(jobId, state, expectedState);
        }
    }
}
