using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>The grouping of the failed tasks: which messages are the same failure, and what a group tells.</summary>
[TestFixture]
public sealed class FailureGroupsTests
{
    private static readonly DateTime Now = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);

    [TestCase(null, null)]
    [TestCase("   ", null)]
    [TestCase("The disk is full", "The disk is full")]
    [TestCase("Task 3f2504e0-4f89-11d3-9a0c-0305e82c3301 was lost", "Task <id> was lost")]
    [TestCase("Object 0123456789abcdef and 0xDEAD are locked, facade unchanged", "Object <id> and <id> are locked, facade unchanged")]
    [TestCase("Cannot read /srv/data/ds/a.tif: denied", "Cannot read <path>: denied")]
    [TestCase(@"Cannot read C:\data\ds\a.tif or \\host\share\b.tif", "Cannot read <path> or <path>")]
    [TestCase("Cannot read photos/DJI_0012.JPG.", "Cannot read <path>")]
    [TestCase("GET https://node:3000/task/12?token=abc failed", "GET <url> failed")]
    [TestCase("""Entry 'my photos/a b.jpg' and "c.tif" can't be opened""", """Entry '<name>' and "<name>" can't be opened""")]
    [TestCase("Entry 'O'Brien.tif' is damaged", "Entry '<name>' is damaged")]
    [TestCase("Needs 1.5 GB, 900MB are free after 30 s (12%)", "Needs <n>, <n> are free after <n> (<n>)")]
    [TestCase("Exit code 137 reading EPSG:32632", "Exit code <n> reading EPSG:<n>")]
    public void AMessage_IsMaskedWhereItsRunsDiffer(string? message, string? masked) =>
        FailureFingerprint.Mask(message).ShouldBe(masked);

    private static JobIndex Task_(string id, string? message, DateTime failedAt, string org = "acme",
        string tool = "zip", string? type = "IOException", string state = "Failed") => new()
    {
        JobId = id, OrgSlug = org, DsSlug = "ds", ToolId = tool, ToolVersion = "1", CurrentState = state,
        ErrorType = type, ErrorMessage = message, CreatedAtUtc = failedAt.AddMinutes(-1), FailedAtUtc = failedAt,
        LastStateChangeUtc = failedAt
    };

    private static async Task<FailureReportDto> ReportAsync(string? range, params JobIndex[] rows)
    {
        using var db = TestDb.Create<RegistryContext>();
        await using (var context = db.NewContext())
        {
            context.JobIndices.AddRange(rows);
            await context.SaveChangesAsync();
        }

        await using var read = db.NewContext();
        return await new FailureGroupsService(new JobIndexQuery(read), new FakeTime(Now)).GetAsync(range);
    }

    [Test]
    public async Task TheFailedTasksOfTheWindow_AreGroupedByToolTypeAndMaskedMessage()
    {
        var report = await ReportAsync(null,
            Task_("a1", "Cannot read /data/one.tif", Now.AddHours(-23.5), org: "beta"),
            Task_("a2", "Cannot read /data/two.tif", Now.AddHours(-1.5)),
            Task_("a3", "Cannot read /data/two.tif", Now.AddMinutes(-1)),
            Task_("b1", "Node 7 is down", Now.AddHours(-2)),
            Task_("b2", "Node 7 is down", Now.AddHours(-3)),
            Task_("other-tool", "Node 7 is down", Now.AddHours(-4), tool: "cog"),
            Task_("silent", null, Now.AddHours(-5)),
            // Not failed any more, and failed before the window
            Task_("retried", "Node 7 is down", Now.AddHours(-1), state: "Enqueued"),
            Task_("old", "Node 7 is down", Now.AddHours(-25)));

        report.Range.ShouldBe("24h");
        report.Total.ShouldBe(7);
        report.Groups.Select(g => (g.ToolId, g.Message, g.Count, g.SampleTaskId)).ShouldBe([
            ("zip", "Cannot read <path>", 3, "a3"),
            // The same message in all of its tasks is shown as it is
            ("zip", "Node 7 is down", 2, "b1"),
            ("cog", "Node 7 is down", 1, "other-tool"),
            ("zip", null, 1, "silent")
        ]);
        report.Groups.Select(g => g.Fingerprint).Distinct().Count().ShouldBe(4);

        var read = report.Groups[0];
        read.TaskIds.ShouldBe(["a3", "a2", "a1"]);
        (read.FirstSeen, read.LastSeen, read.ErrorType).ShouldBe((Now.AddHours(-23.5), Now.AddMinutes(-1), "IOException"));
        read.Organizations.ShouldBe(["acme", "beta"]);
        read.OrganizationCount.ShouldBe(2);
        read.Trend.Count.ShouldBe(24);
        read.Trend.Select((count, hour) => (hour, count)).Where(s => s.count > 0)
            .ShouldBe([(0, 1), (22, 1), (23, 1)]);
    }

    [Test]
    public async Task ALargeGroup_CountsEveryTask_AndNamesTheNewestOnly()
    {
        const int size = FailureGroupsService.MaxTaskIds + 1;
        // The first task is the last to have failed
        var rows = Enumerable.Range(0, size)
            .Select(i => Task_($"t{i:D4}", "boom", Now.AddSeconds(-i - 1), org: "org" + i % 11))
            .ToArray();

        var group = (await ReportAsync("7d", rows)).Groups.ShouldHaveSingleItem();

        group.Count.ShouldBe(size);
        group.TaskIds.ShouldBe(rows.Take(FailureGroupsService.MaxTaskIds).Select(r => r.JobId));
        (group.Organizations.Count, group.OrganizationCount).ShouldBe((FailureGroupsService.MaxOrganizations, 11));
    }
}
