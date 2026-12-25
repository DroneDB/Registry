using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// <see cref="JobMetricsService"/>: the figures of one table of tasks on SQLite (the integration project runs the same
/// table on MariaDB), how long an answer is kept and shared, and what its queries log.
/// </summary>
[TestFixture]
public sealed class JobMetricsServiceTests
{
    [Test]
    public async Task TheTasksOfTheTable_GiveTheSeriesThePercentilesAndTheTop()
    {
        using var db = TestDb.Create<RegistryContext>();
        await using (var context = db.NewContext())
            await JobMetricsScenarios.SeedAsync(context);
        using var metrics = JobMetricsScenarios.Service(
            services => services.AddScoped(_ => db.NewContext()).AddScoped<IJobIndexQuery, JobIndexQuery>(),
            new FakeTime(JobMetricsScenarios.Now));

        await JobMetricsScenarios.TheMetrics(metrics);
        await using var read = db.NewContext();
        await JobMetricsScenarios.TheFilters(new JobIndexQuery(read));
    }

    [Test]
    public async Task CallersThatAskTogether_ShareOneRead_WhichIsKeptForAMinute_AndItsCostIsLogged()
    {
        var time = new FakeTime(JobMetricsScenarios.Now);
        var log = new RecordingLogger<JobMetricsService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<EndedTask[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var index = new Mock<IJobIndexQuery>(MockBehavior.Strict);
        index.Setup(i => i.GetFinishedAsync(It.IsAny<TimeWindow>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref reads);
                started.TrySetResult();
                return release.Task;
            });
        using var metrics = JobMetricsScenarios.Service(services => services.AddScoped(_ => index.Object), time, log);

        var callers = Enumerable.Range(0, 5).Select(_ => metrics.SeriesAsync("24h", null, null)).ToArray();
        await started.Task;
        time.Advance(TimeSpan.FromSeconds(2));
        release.SetResult([]);
        await Task.WhenAll(callers);

        reads.ShouldBe(1);
        log.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        log.Entries[0].Message.ShouldContain("2000 ms for 0 rows");

        // The minute counts from the start of the computation
        time.Advance(TimeSpan.FromSeconds(57));
        await metrics.SeriesAsync("24h", null, null);
        reads.ShouldBe(1);
        time.Advance(TimeSpan.FromSeconds(2));
        await metrics.SeriesAsync("24h", null, null);
        reads.ShouldBe(2);

        log.Entries.Count.ShouldBe(1);
        time.Advance(TimeSpan.FromHours(1));
        log.Entries.Count.ShouldBe(2);
        log.Entries[1].Level.ShouldBe(LogLevel.Information);
        log.Entries[1].Message.ShouldContain("p95 2000 ms, maximum 2000 ms over 2 runs");
        time.Advance(TimeSpan.FromHours(2));
        log.Entries.Count.ShouldBe(2);
    }
}
