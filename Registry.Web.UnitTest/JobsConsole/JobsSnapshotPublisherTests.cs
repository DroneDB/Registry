using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary><see cref="JobsSnapshotPublisher"/> on a fake clock: when it reads, for whom, and how often.</summary>
[TestFixture]
public sealed class JobsSnapshotPublisherTests
{
    private FakeTime _time = null!;
    private RecordingLogger<JobsSnapshotPublisher> _log = null!;
    private int _reads;
    // When set, a read waits for the test to end it
    private TaskCompletionSource<JobsSnapshotDto>? _held;
    private Exception? _failure;

    [SetUp]
    public void SetUp()
    {
        _time = new FakeTime(new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc));
        _log = new RecordingLogger<JobsSnapshotPublisher>();
        _reads = 0;
        _held = null;
        _failure = null;
    }

    private JobsSnapshotPublisher Publisher(int seconds = 3) => new(_ => Task.CompletedTask, _ =>
    {
        _reads++;
        if (_failure != null) return Task.FromException<JobsSnapshotDto>(_failure);
        return _held?.Task ?? Task.FromResult(Picture());
    }, TimeSpan.FromSeconds(seconds), _time, _log);

    private JobsSnapshotDto Picture() => new(_time.Now, 0, new JobCountsDto(0, 0, 0, 0, 0, 0, 0, 0, 0), null, [], [],
        [], [], _reads, []);

    private static List<JobsSnapshotDto> Received(JobsSnapshotPublisher.Subscription viewer)
    {
        var pictures = new List<JobsSnapshotDto>();
        while (viewer.Events.TryRead(out var message))
        {
            message.Type.ShouldBe("snapshot");
            pictures.Add(ApiJson.Deserialize<JobsSnapshotDto>(message.Data)!);
        }

        return pictures;
    }

    private void Seconds(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    [Test]
    public void NothingIsReadWithoutViewers_AndTheReadsStopTenSecondsAfterTheLast()
    {
        using var publisher = Publisher();
        Seconds(60);
        _reads.ShouldBe(0);

        var viewer = publisher.Subscribe();
        _reads.ShouldBe(1);
        Received(viewer).ShouldHaveSingleItem();
        Seconds(3);
        _reads.ShouldBe(2);

        viewer.Dispose();
        Seconds(60);
        _reads.ShouldBe(5, "the reads of the 10 seconds after the last viewer");

        // A viewer that comes back within those 10 seconds keeps the reads, and gets the fresh picture at once
        publisher.Subscribe().Dispose();
        Seconds(5);
        using var back = publisher.Subscribe();
        Received(back).ShouldHaveSingleItem().RunningTotal.ShouldBe(_reads);
        var reads = _reads;
        Seconds(30);
        _reads.ShouldBe(reads + 10);
    }

    [Test]
    public void FiveViewers_ShareOneReadPerInterval_AndOneThatFallsBehindGetsTheNewest()
    {
        using var publisher = Publisher();
        var viewers = Enumerable.Range(0, 5).Select(_ => publisher.Subscribe()).ToList();
        _reads.ShouldBe(1);
        viewers.ForEach(v => Received(v).ShouldHaveSingleItem());

        Seconds(3);
        Seconds(3);

        _reads.ShouldBe(3);
        viewers.ForEach(v => Received(v).ShouldHaveSingleItem().RunningTotal.ShouldBe(3));
        viewers.ForEach(v => v.Dispose());
    }

    // A read that takes this long, started by the timer
    private void Read(TimeSpan cost, TimeSpan interval)
    {
        _held = new TaskCompletionSource<JobsSnapshotDto>();
        var reads = _reads;
        _time.Advance(interval);
        _reads.ShouldBe(reads + 1);
        _time.Advance(cost);
        var held = _held;
        _held = null;
        held.SetResult(Picture());
    }

    [Test]
    public async Task SlowReads_MakeItReadLessOften_UntilFiveFastOnesInARow()
    {
        using var publisher = Publisher();
        using var viewer = publisher.Subscribe();
        var interval = TimeSpan.FromSeconds(3);

        // Read cost in seconds, and the interval it leaves
        (double Cost, int Interval)[] reads =
        [
            (1, 6), (2, 12), (4, 24), (7, 30), (8, 30),
            (0.5, 30), (0.5, 30), (0.5, 30), (0.5, 30),
            // Not slow for the present interval, but not fast for the one of the setting: the count starts again
            (1, 30), (0.5, 30), (0.5, 30), (0.5, 30), (0.5, 30), (0.5, 3)
        ];
        foreach (var (cost, expected) in reads)
        {
            Read(TimeSpan.FromSeconds(cost), interval);
            interval = TimeSpan.FromSeconds((await publisher.CurrentAsync()).IntervalSeconds);
            interval.TotalSeconds.ShouldBe(expected, $"after a read of {cost} s");
        }

        var warning = _log.Entries.Where(e => e.Level == LogLevel.Warning).ShouldHaveSingleItem();
        warning.Message.ShouldContain("1000 ms");
    }

    [TestCase(2, 0, 3, "maximum 0 ms over", TestName = "ASlowHourlyInput_IsNotACostOfThePictures")]
    [TestCase(0, 1, 6, "maximum 1000 ms over", TestName = "ASlowReadOfTheRecurringJobs_IsACostOfThePictures")]
    public async Task ASlowInput_IsACostWhenItIsReadOften(int hourly, int recurring, int interval, string cost)
    {
        // The first read of an input takes this long, the next ones no time
        void Takes(ref int seconds)
        {
            var taken = seconds;
            seconds = 0;
            Seconds(taken);
        }

        var monitor = new Mock<IJobsMonitor>();
        monitor.Setup(m => m.IdHeadroom()).Callback(() => Takes(ref hourly)).Returns([]);
        monitor.Setup(m => m.Recurring(It.IsAny<IReadOnlyCollection<string>>())).Callback(() => Takes(ref recurring))
            .Returns([]);
        monitor.Setup(m => m.Servers()).Returns([]);
        monitor.Setup(m => m.Processing()).Returns([]);
        monitor.Setup(m => m.Queues()).Returns([]);
        using var db = TestDb.Create<RegistryContext>();
        // The registrations of the application: which read is a cost is a matter of who makes it
        await using var services = new ServiceCollection().AddLogging().AddOptions().AddMemoryCache()
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<ILogger<JobsSnapshotPublisher>>(_log)
            .AddSingleton(monitor.Object)
            .AddSingleton(Mock.Of<IHostApplicationLifetime>())
            .AddSingleton(new BuildQueueRoutingFilter((_, _) => false))
            .AddSingleton(db.Options).AddScoped(_ => db.NewContext())
            .AddScoped<IJobIndexQuery, JobIndexQuery>()
            .AddJobsConsole()
            .BuildServiceProvider();
        var publisher = services.GetRequiredService<JobsSnapshotPublisher>();

        using var viewer = publisher.Subscribe();

        (await publisher.CurrentAsync()).IntervalSeconds.ShouldBe(interval);
        (hourly, recurring).ShouldBe((0, 0), "both were read");
        Seconds(3600);
        _log.Entries.Where(e => e.Level == LogLevel.Information).ShouldHaveSingleItem().Message.ShouldContain(cost);
    }

    [Test]
    public async Task ASettingAboveTheLongestBackOff_IsNeverMadeFaster()
    {
        using var publisher = Publisher(seconds: 40);
        using var viewer = publisher.Subscribe();

        Read(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(40));

        (await publisher.CurrentAsync()).IntervalSeconds.ShouldBe(40);
        _log.Entries.ShouldNotContain(e => e.Level == LogLevel.Warning);
    }

    [Test]
    public async Task CallersWithoutAStream_ShareOneRead_AndOneThatGivesUpDoesNotEndIt()
    {
        using var publisher = Publisher();
        _held = new TaskCompletionSource<JobsSnapshotDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var leaving = new CancellationTokenSource();

        var left = publisher.CurrentAsync(leaving.Token);
        var callers = Enumerable.Range(0, 5).Select(_ => publisher.CurrentAsync()).ToArray();
        await leaving.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => left);
        _held.SetResult(Picture());
        await Task.WhenAll(callers);

        _reads.ShouldBe(1);
        _held = null;
        await publisher.CurrentAsync();
        _reads.ShouldBe(1);
        Seconds(60);
        _reads.ShouldBe(1, "no timer without a stream");
        await publisher.CurrentAsync();
        _reads.ShouldBe(2);
    }

    [Test]
    public async Task AFailedRead_ReachesTheCallersThatWaitForIt_AndTheReadsGoOn()
    {
        using var publisher = Publisher();
        _failure = new TimeoutException("the database is away");

        using var viewer = publisher.Subscribe();
        await Should.ThrowAsync<TimeoutException>(() => publisher.CurrentAsync());
        Seconds(3);
        _failure = null;
        Seconds(3);

        Received(viewer).ShouldHaveSingleItem();
        _log.Entries.Count(e => e.Level == LogLevel.Error).ShouldBe(1, "once for a run of failures");
    }

    [Test]
    public void TheCostOfTheReads_IsLoggedOnceAnHour()
    {
        using var publisher = Publisher();
        using var viewer = publisher.Subscribe();

        Seconds(3600);

        _log.Entries.Where(e => e.Level == LogLevel.Information).ShouldHaveSingleItem()
            .Message.ShouldContain("p95 0 ms, maximum 0 ms over 1200 runs");
    }
}
