using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// <see cref="JobHealthRules"/>: one row per rule and threshold with the default levels, and some with levels of the
/// settings.
/// </summary>
[TestFixture]
public sealed class JobHealthRulesTests
{
    private static readonly DateTime Now = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);

    private static readonly JobHealthFacts Nothing = new(Now, [], [], [], 0, 0, new SlowHealthFacts([], [], [],
        new Dictionary<string, double> { ["align"] = 1800, ["zip"] = 60 }, []));

    private static JobHealthFacts Queue(string name, int workers, double? latencyMinutes = null) =>
        Nothing with { Queues = [new JobQueueStateDto(name, 0, workers, 0, latencyMinutes * 60)] };

    private static JobHealthFacts Heartbeat(double minutesAgo) => Nothing with
    {
        Servers = [new JobServerFacts("box:jobs:1", "box", "jobs", [], 1, Now, Now.AddMinutes(-minutesAgo))]
    };

    private static JobHealthFacts Host(double minutesAgo) => Nothing with
    {
        Slow = Nothing.Slow with
        {
            Hosts =
            [
                new JobHostHeartbeat
                {
                    Machine = "box", Role = "Default", Version = "1", DisksJson = "[]",
                    UpdatedAtUtc = Now.AddMinutes(-minutesAgo)
                }
            ]
        }
    };

    private static JobHealthFacts Run(string? toolId, double minutes, bool onNode = false) => Nothing with
    {
        Running =
        [
            new RunningJobDto
            {
                JobId = "7", Kind = toolId == null ? "system" : "task", Name = "job", ToolId = toolId,
                StartedAt = Now.AddMinutes(-minutes), WaitingForNode = onNode
            }
        ]
    };

    private static JobHealthFacts Ends(int succeeded, int failed) =>
        Nothing with { SucceededLastHour = succeeded, FailedLastHour = failed };

    private static JobHealthFacts Recurring(string status = "enabled", double? nextRunMinutesAgo = -60,
        string outcome = "done", string? scheduleError = null) => Nothing with
    {
        Slow = Nothing.Slow with
        {
            Recurring =
            [
                new RecurringJobDto("sweep", "Sweep", "Sweeps", null, null,
                    nextRunMinutesAgo is { } ago ? Now.AddMinutes(-ago) : null, status, outcome, null, null, null,
                    outcome == "failed" ? "boom" : null, scheduleError)
            ]
        }
    };

    private static JobHealthFacts Ids(ulong next) =>
        Nothing with { Slow = Nothing.Slow with { Tables = [new TableIdHeadroom("hangfireJob", next, 100)] } };

    private static JobHealthFacts Disk(long free) =>
        Nothing with { Slow = Nothing.Slow with { Disks = [new JobHostDiskDto("datasets", free, 100)] } };

    private static IEnumerable<TestCaseData> Table()
    {
        TestCaseData Row(string name, JobHealthFacts facts, params string[] problems) =>
            new TestCaseData(facts, new JobHealthSettings(), problems).SetArgDisplayNames(name);

        TestCaseData Set(string name, JobHealthSettings settings, JobHealthFacts facts, params string[] problems) =>
            new TestCaseData(facts, settings, problems).SetArgDisplayNames(name);

        yield return Row("a queue nobody serves", Queue("builds", 0),
            "queue-without-server failure builds - - ");
        yield return Row("latency under the warning", Queue("tasks", 1, 15));
        yield return Row("latency warning", Queue("tasks", 1, 16), "queue-latency warning tasks 960 900 ");
        yield return Row("latency failure", Queue("tasks", 1, 61), "queue-latency failure tasks 3660 3600 ");
        yield return Row("rebuilds wait by design", Queue("rebuilds", 1, 600));
        yield return Row("fresh heartbeat", Heartbeat(1));
        yield return Row("old heartbeat", Heartbeat(2), "server-heartbeat warning box:jobs:1 120 60 ");
        yield return Row("very old heartbeat", Heartbeat(6), "server-heartbeat failure box:jobs:1 360 300 ");
        yield return Row("a host heard of lately", Host(5));
        yield return Row("a lost host", Host(6), "host-lost warning box 360 300 ");
        yield return Row("3 times the usual run", Run("align", 90));
        yield return Row("over 3 times the usual run", Run("align", 91), "long-run warning job 5460 5400 7");
        yield return Row("a fast tool, under an hour", Run("zip", 60));
        yield return Row("a fast tool, over an hour", Run("zip", 61), "long-run warning job 3660 3600 7");
        yield return Row("a tool with no usual run", Run("rare", 720));
        yield return Row("a tool with no usual run, too long", Run("rare", 721),
            "long-run warning job 43260 43200 7");
        yield return Row("a system job over 12 hours", Run(null, 721), "long-run warning job 43260 43200 7");
        yield return Row("waits for its node", Run("zip", 2000, onNode: true));
        yield return Row("few failures", Ends(6, 4));
        yield return Row("a rate of exactly the threshold", Ends(45, 5));
        yield return Row("failure rate warning", Ends(35, 5), "failure-rate warning tasks 0.125 0.1 ");
        yield return Row("high rate, too few for a failure", Ends(1, 9), "failure-rate warning tasks 0.9 0.1 ");
        yield return Row("failure rate failure", Ends(20, 10), "failure-rate failure tasks 0.333 0.3 ");
        yield return Row("on time", Recurring(nextRunMinutesAgo: 10));
        yield return Row("late", Recurring(nextRunMinutesAgo: 11), "recurring-late warning sweep 660 600 ");
        yield return Row("disabled", Recurring("disabled", nextRunMinutesAgo: null));
        yield return Row("scheduling error, which hides the lateness",
            Recurring("not-scheduled", nextRunMinutesAgo: 60, scheduleError: "no such time zone"),
            "recurring-not-scheduled failure sweep - - ");
        yield return Row("no next run", Recurring("not-scheduled", nextRunMinutesAgo: null),
            "recurring-not-scheduled failure sweep - - ");
        yield return Row("late and failed", Recurring(nextRunMinutesAgo: 11, outcome: "failed"),
            "recurring-late warning sweep 660 600 ", "recurring-failed warning sweep - - ");
        yield return Row("ids half used", Ids(49));
        yield return Row("ids warning", Ids(50), "id-headroom warning hangfireJob 0.5 0.5 ");
        yield return Row("ids failure", Ids(80), "id-headroom failure hangfireJob 0.8 0.8 ");
        yield return Row("disk with room", Disk(11));
        yield return Row("disk full", Disk(10), "disk-space warning datasets 0.1 0.1 ");
        yield return Set("latency levels of the settings",
            new JobHealthSettings { QueueLatencyWarningMinutes = 1, QueueLatencyFailureMinutes = 2 },
            Queue("tasks", 1, 3), "queue-latency failure tasks 180 120 ");
        yield return Set("long-run factor and minimum of the settings",
            new JobHealthSettings { LongRunFactor = 2, LongRunMinimumMinutes = 1 },
            Run("zip", 3), "long-run warning job 180 120 7");
    }

    [TestCaseSource(nameof(Table))]
    public void TheRulesReportWhatIsWrong(JobHealthFacts facts, JobHealthSettings settings, string[] expected)
    {
        static string Number(double? value) => value is { } number
            ? Math.Round(number, 3).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "-";

        JobHealthRules.Evaluate(facts, settings)
            .Select(p => $"{p.Rule} {p.Level} {p.Subject} {Number(p.Value)} {Number(p.Limit)} {p.JobId}")
            .ShouldBe(expected);
    }
}
