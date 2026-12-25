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
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Filters;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A task whose run was lost (its server stopped or failed while it ran) and that Hangfire runs again: the task keeps
/// its first start, its log keeps the lines of the lost run and says where the new run starts, the new run continues
/// that log, and the server log says it once, as a normal outcome after a stop of the server and as a warning otherwise.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~LostRunTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public class LostRunTests
{
    private const string JobId = "33228";
    private static readonly DateTime Created = new(2026, 1, 9, 13, 10, 0, DateTimeKind.Utc);
    private static readonly DateTime FirstStart = Created.AddSeconds(3);

    private TestDb<RegistryContext> _db = null!;
    private ServiceProvider _services = null!;
    private RecordingLogger<JobIndexStateFilter> _log = null!;

    [SetUp]
    public void SetUp()
    {
        _db = TestDb.CreateFile<RegistryContext>();
        var options = _db.Options;
        _services = new ServiceCollection()
            .AddScoped(_ => new RegistryContext(options))
            .AddScoped<IJobIndexWriter>(sp => new JobIndexWriter(sp.GetRequiredService<RegistryContext>(),
                NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>()))
            .BuildServiceProvider();
        _log = new RecordingLogger<JobIndexStateFilter>();
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    // The lines the lost run stored: two, counted by the cursor
    private static string LostRunLog()
    {
        var buffer = new LogRingBuffer();
        buffer.Append("Masking the borders of big.tif", unixMs: Ms(FirstStart.AddSeconds(1)));
        buffer.Append("50%: writing", unixMs: Ms(FirstStart.AddSeconds(15)));
        return buffer.ToJson();
    }

    private static long Ms(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds();

    private void AddRow(string state = "Processing", string? logTail = null, string jobId = JobId)
    {
        using var db = new RegistryContext(_db.Options);
        db.JobIndices.Add(new JobIndex
        {
            JobId = jobId, OrgSlug = "org", DsSlug = "ds", ToolId = "mask-borders", CurrentState = state,
            CreatedAtUtc = Created, LastStateChangeUtc = state == "Processing" ? FirstStart : Created,
            ProcessingAtUtc = state == "Processing" ? FirstStart : null, LogTailJson = logTail,
            AttemptCount = state == "Processing" ? 1 : 0
        });
        db.SaveChanges();
    }

    private JobIndex Row(string jobId = JobId)
    {
        using var db = new RegistryContext(_db.Options);
        return db.JobIndices.AsNoTracking().Single(j => j.JobId == jobId);
    }

    // The change a worker applies when it takes the job: Processing, over the state the job had
    private void Start(string oldState, DateTime? stoppedAt = null)
    {
        var connection = new Mock<JobStorageConnection>();
        connection.Setup(c => c.GetJobParameter(JobId, LostRun.StoppedAtParameter))
            .Returns(stoppedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)!);
        var context = new ApplyStateContext(new InMemoryStorage(), connection.Object, Mock.Of<IWriteOnlyTransaction>(),
            new BackgroundJob(JobId, Job.FromExpression<HealthCheckJob>(j => j.Ping(null)), Created), new WorkerState(),
            oldState);

        new JobIndexStateFilter(Scopes, _log).OnStateApplied(context, Mock.Of<IWriteOnlyTransaction>());
    }

    [Test]
    public void ARunAfterALostOne_KeepsTheFirstStart_AndTheLogNotesItAfterTheLinesOfTheLostRun()
    {
        AddRow(logTail: LostRunLog());

        Start(oldState: ProcessingState.StateName);

        var row = Row();
        row.CurrentState.ShouldBe(ProcessingState.StateName);
        row.ProcessingAtUtc.ShouldBe(FirstStart, "the task started when the lost run did: it waited only before that");
        row.LastStateChangeUtc!.Value.ShouldBeGreaterThan(FirstStart);
        row.AttemptCount.ShouldBe(1, "the run takes the place of the lost one: it is no further attempt");
        var log = LogTailSnapshot.Parse(row.LogTailJson);
        log.Lines.Select(l => l.Msg).ShouldBe(["Masking the borders of big.tif", "50%: writing", LostRun.Note]);
        log.Cursor.ShouldBe(3, "the note is one more line of the log");
        log.AsStrings()[^1].ShouldEndWith("] " + LostRun.Note);
    }

    [Test]
    public void ALostRunThatStoredNoLine_GetsTheNoteAlone()
    {
        AddRow();

        Start(oldState: ProcessingState.StateName);

        LogTailSnapshot.Parse(Row().LogTailJson).Lines.ShouldHaveSingleItem().Msg.ShouldBe(LostRun.Note);
        Row().ProcessingAtUtc.ShouldBe(FirstStart);
    }

    [Test]
    public void AFirstRun_StartsNow_AndItsLogGetsNoNote()
    {
        AddRow(state: EnqueuedState.StateName);
        var before = DateTime.UtcNow.AddSeconds(-1);

        Start(oldState: EnqueuedState.StateName);

        var row = Row();
        row.ProcessingAtUtc!.Value.ShouldBeGreaterThan(before);
        row.LogTailJson.ShouldBeNull();
        _log.Entries.ShouldBeEmpty();
    }

    [Test]
    public void ALostRunThatAStopOfItsServerEnded_IsLoggedAsANormalOutcome()
    {
        AddRow();

        Start(oldState: ProcessingState.StateName, stoppedAt: FirstStart.AddSeconds(19));

        var entry = _log.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Message.ShouldBe($"Job {JobId} runs again from the start: its server stopped while it ran");
    }

    [Test]
    public void ALostRunWithoutAStopMark_OrWithTheMarkOfAnEarlierRun_IsAWarning()
    {
        AddRow();
        Start(oldState: ProcessingState.StateName);

        // The mark of a run before the lost one, which a stop ended: the lost run, which started later, was not
        using (var db = new RegistryContext(_db.Options))
        {
            db.JobIndices.Where(j => j.JobId == JobId).ExecuteUpdate(s => s
                .SetProperty(j => j.LastStateChangeUtc, FirstStart.AddMinutes(5)));
        }

        Start(oldState: ProcessingState.StateName, stoppedAt: FirstStart.AddSeconds(19));

        _log.Entries.Select(e => e.Level).ShouldBe([LogLevel.Warning, LogLevel.Warning]);
        _log.Entries[0].Message.ShouldStartWith($"Job {JobId} runs again from the start: its last run was lost");
    }

    [Test]
    public void TheStopMark_IsWrittenOnlyForARunThatTheStopOfItsServerEnded()
    {
        Performed(new OperationCanceledException(), shutdown: true).ShouldNotBeNull("a stop of the server ended it");
        Performed(new OperationCanceledException(), shutdown: false).ShouldBeNull("a cancel of the task, not a stop");
        Performed(new InvalidOperationException("boom"), shutdown: true).ShouldBeNull("it failed");
        Performed(null, shutdown: true).ShouldBeNull("it ended");
    }

    // The mark the filter writes at the end of a run (null: none)
    private static DateTime? Performed(Exception? error, bool shutdown)
    {
        string? written = null;
        var connection = new Mock<IStorageConnection>();
        connection.Setup(c => c.SetJobParameter(JobId, LostRun.StoppedAtParameter, It.IsAny<string>()))
            .Callback<string, string, string>((_, _, value) => written = value);
        connection.Setup(c => c.GetJobParameter(JobId, LostRun.StoppedAtParameter)).Returns(() => written!);
        var token = new Mock<IJobCancellationToken>();
        token.SetupGet(t => t.ShutdownToken).Returns(new CancellationToken(shutdown));
        var perform = new PerformContext(null, connection.Object,
            new BackgroundJob(JobId, Job.FromExpression<HealthCheckJob>(j => j.Ping(null)), Created), token.Object);

        new RunStopMarkFilter(NullLogger<RunStopMarkFilter>.Instance)
            .OnPerformed(new PerformedContext(perform, null, false, error));
        return LostRun.StopOf(connection.Object, JobId);
    }

    [Test]
    public void ABuildRun_ContinuesTheLogItsTaskStored()
    {
        AddRow(logTail: LogTailSnapshot.AppendLine(LostRunLog(), LostRun.Note, FirstStart.AddSeconds(25)));
        var perform = new PerformContext(null, Mock.Of<IStorageConnection>(),
            new BackgroundJob(JobId, Job.FromExpression<DdbJobs>(j => j.Build("org", Guid.Empty, "big.tif", false, null)),
                Created), Mock.Of<IJobCancellationToken>());

        new BuildLogCaptureFilter(Scopes, NullLogger<BuildLogCaptureFilter>.Instance)
            .OnPerforming(new PerformingContext(perform));

        var buffer = perform.Items[BuildLogCaptureFilter.BufferKey].ShouldBeOfType<LogRingBuffer>();
        buffer.Append("Building big.tif");
        var log = buffer.Snapshot();
        log.Lines.Select(l => l.Msg).ShouldBe(["Masking the borders of big.tif", "50%: writing", LostRun.Note,
            "Building big.tif"]);
        log.Cursor.ShouldBe(4);
    }

    [Test]
    public void AContinuedLog_KeepsItsCursor_AndAppliesTheLimitsOfTheNewRun()
    {
        var stored = new LogRingBuffer(maxLines: 3);
        for (var i = 1; i <= 5; i++)
            stored.Append($"line {i}");

        var continued = LogRingBuffer.Continuing(stored.ToJson(), maxLines: 2);
        continued.Append("line 6");

        var log = continued.Snapshot();
        log.Lines.Select(l => l.Msg).ShouldBe(["line 5", "line 6"]);
        log.Cursor.ShouldBe(6, "the cursor counts every line the task logged");
        log.TruncatedFromTail.ShouldBe(4);
        LogRingBuffer.Continuing(null).Snapshot().Lines.ShouldBeEmpty();
        LogRingBuffer.Continuing("not json").Snapshot().Cursor.ShouldBe(0);
    }

    // A job store and its state machine with the filters of a host that take part, the global retry policy included
    private (InMemoryStorage Storage, BackgroundJobClient Client, string JobId) QueuedJob()
    {
        var storage = new InMemoryStorage(new InMemoryStorageOptions { IdType = InMemoryStorageIdType.Guid });
        var client = new BackgroundJobClient(storage, new JobFilterCollection
        {
            new AutomaticRetryAttribute { Attempts = 10 }, new JobIndexStateFilter(Scopes, _log),
            new LostRunLimitFilter(NullLogger<LostRunLimitFilter>.Instance)
        });
        var jobId = client.Create(() => LostRunProbe.Run(CancellationToken.None), new EnqueuedState());
        AddRow(state: EnqueuedState.StateName, jobId: jobId);
        return (storage, client, jobId);
    }

    // A worker takes the job, as Hangfire does it; returns the state the job got
    private static string? Take(InMemoryStorage storage, BackgroundJobClient client, string jobId, DateTime start)
    {
        client.ChangeState(jobId, new StartedState(start));
        using var connection = storage.GetConnection();
        return connection.GetStateData(jobId).Name;
    }

    private sealed class StartedState(DateTime start) : IState
    {
        public string Name => ProcessingState.StateName;
        public string Reason => "test";
        public bool IsFinal => false;
        public bool IgnoreJobLoadException => false;
        public Dictionary<string, string> SerializeData() => new() { ["StartedAt"] = JobHelper.SerializeDateTime(start) };
    }

    [Test]
    public void AJobWhoseServerFailsEachTimeItRuns_RunsOnceMore_AndThenFailsWithTheReason()
    {
        var (storage, client, jobId) = QueuedJob();
        using var _ = storage;

        Take(storage, client, jobId, FirstStart).ShouldBe(ProcessingState.StateName);
        Take(storage, client, jobId, FirstStart.AddHours(4)).ShouldBe(ProcessingState.StateName,
            "another job may have ended the server");
        Take(storage, client, jobId, FirstStart.AddHours(8)).ShouldBe(FailedState.StateName,
            "not Scheduled: the retry policy does not queue it once more");

        var row = Row(jobId);
        row.CurrentState.ShouldBe(FailedState.StateName);
        row.ErrorType.ShouldBe(nameof(ServerFailedWhileRunningException));
        row.ErrorMessage!.ShouldStartWith("The server failed 2 times while this task ran");

        // Somebody runs it again: it gets its run, and the next failure of the server is the last
        client.ChangeState(jobId, new EnqueuedState()).ShouldBeTrue();
        Take(storage, client, jobId, FirstStart.AddHours(9)).ShouldBe(ProcessingState.StateName);
        Take(storage, client, jobId, FirstStart.AddHours(13)).ShouldBe(FailedState.StateName);
    }

    [Test]
    public void PlannedStopsOfTheServer_AreNotCounted()
    {
        var (storage, client, jobId) = QueuedJob();
        using var _ = storage;
        var start = FirstStart;
        Take(storage, client, jobId, start);

        for (var restart = 0; restart < 5; restart++)
        {
            using (var connection = storage.GetConnection())
                connection.SetJobParameter(jobId, LostRun.StoppedAtParameter,
                    start.AddMinutes(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            start = start.AddMinutes(2);
            Take(storage, client, jobId, start).ShouldBe(ProcessingState.StateName);
        }

        // The mark of the last stop is older than this run: the server failed
        Take(storage, client, jobId, start.AddHours(4)).ShouldBe(ProcessingState.StateName);
        Take(storage, client, jobId, start.AddHours(8)).ShouldBe(FailedState.StateName);
    }

    /// <summary>
    /// The whole path on a real job server: a run that the stop of its server ends, and the run of the next server, which
    /// takes the job again. The task keeps its first start, its log has the note, and the server log says it once, as a
    /// normal outcome.
    /// </summary>
    [Test]
    public async Task AJobThatItsServerStopEnded_RunsAgainOnTheNextServer_WithItsFirstStartAndTheNote()
    {
        LostRunProbe.Reset();
        using var storage = new InMemoryStorage(new InMemoryStorageOptions { IdType = InMemoryStorageIdType.Guid });
        var filters = new JobFilterCollection
        {
            new JobIndexStateFilter(Scopes, _log), new RunStopMarkFilter(NullLogger<RunStopMarkFilter>.Instance)
        };
        var client = new BackgroundJobClient(storage, filters);
        var jobId = client.Create(() => LostRunProbe.Run(CancellationToken.None), new ScheduledState(TimeSpan.FromDays(1)));
        AddRow(state: ScheduledState.StateName, jobId: jobId);
        var options = new BackgroundJobServerOptions
        {
            WorkerCount = 1, Activator = new JobActivator(), FilterProvider = filters,
            SchedulePollingInterval = TimeSpan.FromDays(1)
        };

        DateTime firstStart;
        using (new BackgroundJobServer(options, storage))
        {
            client.ChangeState(jobId, new EnqueuedState(), ScheduledState.StateName).ShouldBeTrue();
            (await LostRunProbe.FirstRunEntered.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();
            firstStart = Row(jobId).ProcessingAtUtc!.Value;
        }

        using (new BackgroundJobServer(options, storage))
            (await LostRunProbe.SecondRunEnded.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue();

        var row = Row(jobId);
        row.ProcessingAtUtc.ShouldBe(firstStart, "the task keeps the start of the run that was lost");
        LogTailSnapshot.Parse(row.LogTailJson).Lines.ShouldHaveSingleItem().Msg.ShouldBe(LostRun.Note);
        var entry = _log.Entries.Where(e => e.Level >= LogLevel.Information).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Message.ShouldContain("its server stopped while it ran");
    }
}

/// <summary>A job whose first run waits for the stop of its server, and whose next run ends at once.</summary>
public static class LostRunProbe
{
    private static int _runs;

    public static TaskCompletionSource<bool> FirstRunEntered { get; private set; } = new();
    public static TaskCompletionSource<bool> SecondRunEnded { get; private set; } = new();

    public static void Reset()
    {
        _runs = 0;
        FirstRunEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SecondRunEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Run(CancellationToken ct)
    {
        if (Interlocked.Increment(ref _runs) > 1)
        {
            SecondRunEnded.TrySetResult(true);
            return;
        }

        FirstRunEntered.TrySetResult(true);
        ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
        ct.ThrowIfCancellationRequested();
    }
}
