using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The filters of <c>GET /sys/tasks</c> through HTTP: one row per filter over one set of tasks, and one per refused
/// value (a 400 that names the key). The list and its <c>total</c> agree.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~AdminTasksFilterHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class AdminTasksFilterHttpTests : IDisposable
{
    private const string Org = "flt";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var now = DateTime.UtcNow;

        JobIndex Add(string id, string tool, string state, TimeSpan age, string org = Org)
        {
            var row = new JobIndex
            {
                JobId = id, OrgSlug = org, DsSlug = "ds", ToolId = tool, ToolVersion = "1", CurrentState = state,
                CreatedAtUtc = now - age, LastStateChangeUtc = now - age, Queue = "tasks", AttemptCount = 1
            };
            context.JobIndices.Add(row);
            return row;
        }

        // The usual run of align: 20 runs of 10 s
        for (var i = 0; i < 20; i++)
        {
            var run = Add($"usual-{i}", "align", "Succeeded", TimeSpan.FromDays(10), "base");
            run.ProcessingAtUtc = now.AddDays(-2);
            run.SucceededAtUtc = now.AddDays(-2).AddSeconds(10);
        }

        var failedToday = Add("failed-today", "zip", "Failed", TimeSpan.FromDays(3));
        (failedToday.FailedAtUtc, failedToday.Path, failedToday.ErrorMessage) =
            (now.AddHours(-1), "a/report_100%.tif", "The disk is full");

        var queued = Add("queued", "build", "Enqueued", TimeSpan.FromMinutes(10));
        (queued.Queue, queued.DsSlug, queued.Path) = ("builds", "other", "a/reportX100Y.tif");

        var onNode = Add("on-node", "align", "Processing", TimeSpan.FromHours(2));
        (onNode.WaitingForNode, onNode.ProcessingAtUtc, onNode.NodeId, onNode.NodeLabel, onNode.AttemptCount) =
            (true, now.AddHours(-1), "node-1", "Lab node", 2);

        var slow = Add("slow-running", "align", "Processing", TimeSpan.FromHours(2));
        (slow.ProcessingAtUtc, slow.UserId) = (now.AddHours(-1), "someone");

        var quick = Add("quick-done", "align", "Succeeded", TimeSpan.FromHours(3));
        (quick.ProcessingAtUtc, quick.SucceededAtUtc) = (now.AddHours(-2), now.AddHours(-2).AddSeconds(2));

        // Succeeded days ago; an earlier attempt failed within the hour, which is not when it finished
        var retried = Add("retried", "zip", "Succeeded", TimeSpan.FromDays(5));
        (retried.SucceededAtUtc, retried.FailedAtUtc) = (now.AddDays(-3), now.AddMinutes(-30));

        var cancelled = Add("cancelled", "zip", "Deleted", TimeSpan.FromHours(1));
        cancelled.DeletedAtUtc = now.AddMinutes(-30);

        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> GetAsync(string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/sys/tasks?" + query)
            .AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static string Days(int ago) => DateTime.UtcNow.AddDays(-ago).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",
        System.Globalization.CultureInfo.InvariantCulture);

    private static readonly object[] Filters =
    [
        new object[] { "toolId=zip", "failed-today,retried,cancelled" },
        new object[] { "state=Processing", "slow-running" },
        new object[] { "state=Enqueued", "queued,on-node" },
        new object[] { "userId=someone", "slow-running" },
        new object[] { "waiting=node", "on-node" },
        new object[] { "queue=builds", "queued" },
        new object[] { "dsSlug=other", "queued" },
        new object[] { "nodeId=node-1", "on-node" },
        new object[] { "created=1h", "queued" },
        new object[] { "finished=24h", "failed-today,quick-done" },
        new object[] { "state=Failed&finished=1h", "" },
        new object[] { "slow=1", "slow-running" },
        new object[] { "q=REPORT_100%25", "failed-today" },
        new object[] { "q=disk+is", "failed-today" },
        new object[] { "q=oth", "queued" },
        new object[] { "ids=queued,on-node,,absent", "queued,on-node" },
        new object[] { "toolId=zip&finished=7d&q=report", "failed-today" }
    ];

    [TestCaseSource(nameof(Filters))]
    public async Task AFilter_ListsAndCountsTheTasksItTakes(string query, string expected)
    {
        var (status, body) = await GetAsync($"orgSlug={Org}&{query}");

        status.ShouldBe(HttpStatusCode.OK);
        var ids = body["items"]!.AsArray().Select(i => i!["taskId"]!.GetValue<string>()).ToArray();
        var wanted = expected.Split(',', StringSplitOptions.RemoveEmptyEntries);
        ids.Order().ShouldBe(wanted.Order());
        body["total"]!.GetValue<long>().ShouldBe(wanted.Length);
    }

    [Test]
    public async Task AWindowFromTo_TakesWhatItsTimesEnclose()
    {
        var (status, body) = await GetAsync($"orgSlug={Org}&created={Days(4)}..{Days(2)}");

        status.ShouldBe(HttpStatusCode.OK);
        body["items"]!.AsArray().Single()!["taskId"]!.GetValue<string>().ShouldBe("failed-today");
    }

    [Test]
    public async Task ARow_TellsItsQueueItsAttemptsAndItsNode()
    {
        var row = (await GetAsync("ids=on-node")).Body["items"]!.AsArray().Single()!;

        (row["queue"]!.GetValue<string>(), row["attemptCount"]!.GetValue<int>(), row["nodeId"]!.GetValue<string>(),
            row["nodeLabel"]!.GetValue<string>()).ShouldBe(("tasks", 2, "node-1", "Lab node"));
    }

    [TestCase("waiting=slot", "waiting")]
    [TestCase("created=2d", "created")]
    [TestCase("finished=2026-01-02T00:00:00Z..2026-01-01T00:00:00Z", "finished")]
    [TestCase("finished=yesterday..today", "finished")]
    [TestCase("slow=yes", "slow")]
    [TestCase("ids=1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51", "ids")]
    public async Task ARefusedValue_Is400ThatNamesItsKey(string query, string key)
    {
        var (status, body) = await GetAsync(query);

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["errors"]!.AsObject().Select(e => e.Key).ShouldBe([key]);
    }
}
