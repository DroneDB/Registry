using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// One table of tasks and what the metrics and the task filters make of it. The unit project runs it on SQLite and the
/// integration project on MariaDB, whose statements differ.
/// </summary>
public static class JobMetricsScenarios
{
    public static readonly DateTime Now = new(2026, 3, 10, 12, 30, 0, DateTimeKind.Utc);

    private const string Build = "DdbJobs.Build";

    private static readonly DateTime Today = new(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(int hour, int minute, int second = 0) => Today + new TimeSpan(hour, minute, second);

    /// <summary>
    /// The metrics at <paramref name="time"/> over the job index that <paramref name="jobIndex"/> registers, read in a
    /// scope of its own each time. The user <c>u1</c> is called alice; no other user is known.
    /// </summary>
    public static JobMetricsService Service(Action<IServiceCollection> jobIndex, TimeProvider time,
        Microsoft.Extensions.Logging.ILogger<JobMetricsService>? log = null)
    {
        var names = new Mock<TaskUserNames>(MockBehavior.Strict, new object[] { null! });
        names.Setup(n => n.ResolveAsync(It.IsAny<IEnumerable<string?>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["u1"] = "alice" });
        var services = new ServiceCollection().AddScoped(_ => names.Object);
        jobIndex(services);
        return new JobMetricsService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new MemoryCache(new MemoryCacheOptions()),
            new BuildQueueRoutingFilter((toolId, _) => toolId == "splat"), time,
            log ?? NullLogger<JobMetricsService>.Instance);
    }

    private static JobIndex Row(string id, string tool, string state, DateTime created, string org = "o1",
        string? user = null) => new()
    {
        JobId = id, OrgSlug = org, DsSlug = "ds", ToolId = tool, ToolVersion = "1", CurrentState = state,
        CreatedAtUtc = created, LastStateChangeUtc = created, UserId = user, Queue = "tasks", AttemptCount = 1
    };

    /// <summary>Stores the table.</summary>
    public static async Task SeedAsync(RegistryContext db)
    {
        // Older than a day, within the 30 days of the usual run time: 20 runs of align (1 to 20 s) and 19 of "few"
        for (var i = 1; i <= 20; i++)
        {
            var start = Now.AddDays(-2).AddMinutes(i);
            var row = Row($"align-{i}", "align", "Succeeded", start.AddDays(-3), org: "old");
            row.ProcessingAtUtc = start;
            row.SucceededAtUtc = start.AddSeconds(i);
            db.JobIndices.Add(row);
            if (i == 20) continue;

            var few = Row($"few-{i}", "few", "Succeeded", start.AddDays(-3), org: "old");
            few.ProcessingAtUtc = start;
            few.SucceededAtUtc = start.AddSeconds(i);
            db.JobIndices.Add(few);
        }

        // A build from before the attempts were counted, which names the wrong queue
        var build = Row("r1", "build", "Succeeded", At(11, 0));
        (build.AttemptCount, build.MethodDisplay) = (null, Build);
        (build.ProcessingAtUtc, build.SucceededAtUtc) = (At(11, 0, 10), At(11, 1));

        var first = Row("r2", "align", "Succeeded", At(11, 5), user: "u1");
        (first.ProcessingAtUtc, first.SucceededAtUtc, first.Path) = (At(11, 5, 20), At(11, 5, 50), "dir/Report_100%.tif");

        var retried = Row("r3", "align", "Succeeded", At(10, 0), user: "u1");
        (retried.AttemptCount, retried.Path, retried.TargetLabel) = (3, "dir/reportX100Y.tif", "North Église");
        (retried.ProcessingAtUtc, retried.SucceededAtUtc) = (At(11, 30), At(11, 30, 40));

        var failed = Row("r4", "align", "Failed", At(12, 0), org: "o2", user: "u2");
        (failed.ProcessingAtUtc, failed.FailedAtUtc, failed.ErrorMessage) =
            (At(12, 0, 40), At(12, 10), @"Cannot read C:\data");

        // Succeeded three days ago: the failure of an earlier attempt is not an end of today
        var oldStamp = Row("r5", "zip", "Succeeded", Now.AddDays(-4), org: "old");
        (oldStamp.AttemptCount, oldStamp.FailedAtUtc, oldStamp.ProcessingAtUtc, oldStamp.SucceededAtUtc) =
            (2, At(12, 20), Now.AddDays(-3), Now.AddDays(-3).AddSeconds(5));

        var deleted = Row("r6", "zip", "Deleted", Now.AddDays(-4), org: "old");
        (deleted.ProcessingAtUtc, deleted.SucceededAtUtc, deleted.DeletedAtUtc) = (At(11, 0), At(12, 0), At(12, 0));

        var running = Row("r8", "align", "Processing", At(11, 59), org: "o2", user: MagicStrings.AutoBuildServiceUserId);
        (running.ProcessingAtUtc, running.FailedAtUtc) = (At(12, 0), At(12, 0));

        var onNode = Row("r9", "align", "Processing", Now.AddDays(-4), org: "old");
        (onNode.WaitingForNode, onNode.ProcessingAtUtc) = (true, Now.AddDays(-4));

        db.JobIndices.AddRange(build, first, retried, failed, oldStamp, deleted, running, onNode);
        await db.SaveChangesAsync();
    }

    public static async Task TheMetrics(JobMetricsService metrics)
    {
        await TheUsualRunTimes(metrics);
        await TheSeries(metrics);
        await TheQueues(metrics);
        await TheTop(metrics);
    }

    private static async Task TheUsualRunTimes(JobMetricsService metrics)
    {
        // 22 runs of align in 30 days: the 21st of them (1..20, 30, 40). "few" has 19, one too few
        (await metrics.RunP95Async()).ShouldBe(new Dictionary<string, double> { ["align"] = 30 });
    }

    private static async Task TheSeries(JobMetricsService metrics)
    {
        var day = await metrics.SeriesAsync("24h", "3600", null);
        (day.Range, day.BucketSeconds, day.Group, day.Buckets.Count).ShouldBe(("24h", 3600, "kind", 24));
        day.Buckets[0].ShouldBe(At(13, 0).AddDays(-1));
        day.Buckets[^1].ShouldBe(At(12, 0));
        Filled(day.Succeeded).ShouldBe(["build 22:1", "task 22:2"]);
        Filled(day.Failed).ShouldBe(["task 23:1"]);
        // Only the tasks that started once: 20 s in the hour of 11, 40 s in the hour of 12
        day.WaitP95.Skip(22).ShouldBe([20d, 40d]);
        day.WaitP95.Take(22).ShouldAllBe(w => w == null);

        Filled((await metrics.SeriesAsync("24h", null, "queue")).Succeeded).ShouldBe(["builds 22:1", "tasks 22:2"]);
        Filled((await metrics.SeriesAsync("24h", null, "tool")).Succeeded).ShouldBe(["align 22:2", "build 22:1"]);

        // Minutes: the first bucket is 11:31, so only the failure of 12:10 is in
        var hour = await metrics.SeriesAsync("60m", null, "kind");
        (hour.Buckets.Count, hour.Buckets[0], hour.Succeeded.Count).ShouldBe((60, At(11, 31), 0));
        Filled(hour.Failed).ShouldBe(["task 39:1"]);

        var week = await metrics.SeriesAsync("7d", null, null);
        (week.BucketSeconds, week.Buckets.Count, week.Buckets[^1]).ShouldBe((21600, 28, At(12, 0)));
        var month = await metrics.SeriesAsync("30d", null, null);
        (month.BucketSeconds, month.Buckets.Count, month.Buckets[^1]).ShouldBe((86400, 30, Today));

        foreach (var (range, bucket, group, field) in new[]
                 {
                     ("1y", (string?)null, (string?)null, "range"), ("24h", "60", null, "bucket"),
                     ("24h", null, "user", "group")
                 })
            (await Should.ThrowAsync<InvalidFieldException>(() => metrics.SeriesAsync(range, bucket, group)))
                .Field.ShouldBe(field);
    }

    private static IEnumerable<string> Filled(IEnumerable<JobSeriesDto> series) =>
        series.Select(s => s.Key + " " + string.Join(",",
            s.Values.Select((v, i) => (v, i)).Where(x => x.v > 0).Select(x => $"{x.i}:{x.v}")));

    private static async Task TheQueues(JobMetricsService metrics)
    {
        // The run that failed after 560 s is a run too
        (await metrics.QueuesAsync()).ShouldBe([
            new QueueMetricsDto("builds", 0, 0, new JobPercentilesDto(1, null, null, 50, 50)),
            new QueueMetricsDto("rebuilds", 0, 0, null),
            new QueueMetricsDto("tasks", 1, 1, new JobPercentilesDto(3, 20, 40, 40, 560)),
            new QueueMetricsDto("default", 0, 0, null)
        ]);
    }

    private static async Task TheTop(JobMetricsService metrics)
    {
        var top = await metrics.TopAsync();

        top.FailedTasks.ShouldBe(1);
        top.FailingTools.ShouldBe([new FailingToolDto("align", 1)]);
        top.Organizations.ShouldBe([new OrganizationActivityDto("o1", 3), new OrganizationActivityDto("o2", 2)]);
        // The automatic build service is not a user
        top.Users.ShouldBe([new UserActivityDto("u1", "alice", 2), new UserActivityDto("u2", null, 1)]);
        top.BuildRunP95.ShouldBeNull();
        top.Tools.ShouldBe([
            new ToolPercentilesDto("align", 3, 20, 40, 40, 560),
            new ToolPercentilesDto("build", 1, null, null, 50, 50)
        ]);
    }

    /// <summary>The conditions of the task list whose statements differ between the providers.</summary>
    public static async Task TheFilters(IJobIndexQuery index)
    {
        async Task Takes(JobTaskFilter where, params string[] expected)
        {
            var rows = await index.QueryGlobalAsync(new JobIndexGlobalQueryFilter(where, Take: 200));
            rows.Select(r => r.JobId).Order().ShouldBe(expected.Order(), where.ToString());
            (await index.CountGlobalAsync(where)).ShouldBe(expected.Length);
        }

        var day = new TimeWindow(Now.AddHours(-24));
        await Takes(new JobTaskFilter { Finished = day }, "r1", "r2", "r3", "r4");
        await Takes(new JobTaskFilter { Finished = new TimeWindow(At(11, 5), At(11, 30, 40)) }, "r2");
        await Takes(new JobTaskFilter { Created = new TimeWindow(At(11, 0), At(12, 0)) }, "r1", "r2", "r8");

        // Longer than 30 s: a run of 40 s, one of 560 s and one that runs since half an hour; not one of exactly 30 s,
        // nor the task that waits for its node, nor a tool without a usual run time
        var slow = new SlowRuns(Now, new Dictionary<string, double> { ["align"] = 30 });
        await Takes(new JobTaskFilter { Slow = slow }, "r3", "r4", "r8");
        await Takes(new JobTaskFilter { Slow = new SlowRuns(Now, new Dictionary<string, double>()) });
        // Fractions of a second count, on a run of exactly 30 s
        SlowRuns Over(double seconds) => new(Now, new Dictionary<string, double> { ["align"] = seconds });
        await Takes(new JobTaskFilter { Slow = Over(29.6), Finished = new TimeWindow(At(11, 5), At(11, 6)) }, "r2");
        await Takes(new JobTaskFilter { Slow = Over(30.4), Finished = new TimeWindow(At(11, 5), At(11, 6)) });
        await Takes(new JobTaskFilter { WaitingForNode = true }, "r9");

        // Wildcards are text, the letter case is not looked at, and path, label and error are all searched
        await Takes(new JobTaskFilter { Text = "report_100%" }, "r2");
        await Takes(new JobTaskFilter { Text = "NORTH" }, "r3");
        await Takes(new JobTaskFilter { Text = "Église" }, "r3");
        await Takes(new JobTaskFilter { Text = @"c:\data" }, "r4");
        await Takes(new JobTaskFilter { Text = "%" }, "r2");
        await Takes(new JobTaskFilter { Text = "report", Ids = ["r3", "r4"] }, "r3");

        // The tasks that are failed now, with as much of their message as is asked for
        (await index.GetFailedAsync(day, 6)).ShouldBe(
            [new FailedTask("r4", "align", null, "Cannot", At(12, 10), "o2")]);
    }
}
