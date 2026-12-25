using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// The answers of the <c>/sys/jobs</c> endpoints through HTTP (their admin gate is in <c>AdminOnlyPolicyTests</c>), and
/// the drawer data of a task and of a system job.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class JobsConsoleHttpTests : IDisposable
{
    private const string Org = "jc";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _failedJob = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        _client = _factory.CreateClient();
        await _factory.CreateUserAsync("jobs-user");

        var storage = _factory.Services.GetRequiredService<JobStorage>();
        var client = new BackgroundJobClient(storage, new Hangfire.Common.JobFilterCollection());
        using (MonitoredJobs.Server(storage, "box:jobs", 1, "console"))
        {
            _failedJob = client.Create(() => MonitoredJobs.Fail(null), new EnqueuedState("console"));
            MonitoredJobs.Reaches(storage, _failedJob, FailedState.StateName);
        }

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var now = DateTime.UtcNow;

        JobIndex Add(string id, string state, string? user = "u1", string? parent = null)
        {
            var row = new JobIndex
            {
                JobId = id, OrgSlug = Org, DsSlug = "ds", ToolId = "zip", ToolVersion = "1", CurrentState = state,
                UserId = user, CreatedAtUtc = now.AddHours(-2), LastStateChangeUtc = now.AddHours(-1),
                ParentJobId = parent, WorkflowExecutionId = "flow"
            };
            context.JobIndices.Add(row);
            return row;
        }

        var parent = Add("parent", "Succeeded");
        parent.SucceededAtUtc = now.AddHours(-1);
        var failed = Add("failed", "Failed", parent: "parent");
        (failed.ProcessingAtUtc, failed.FailedAtUtc, failed.ErrorType, failed.ErrorMessage, failed.AttemptCount,
            failed.RequestHash, failed.WorkerServerId) =
            (now.AddHours(-1.5), now.AddHours(-1), "IOException", "The disk is full", 2, "abc", "box:jobs:9");
        Add("child", "Waiting", parent: "failed");
        Add("sibling", "Processing");
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> GetAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url)
            .AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private async Task<JsonNode> OkAsync(string url)
    {
        var (status, body) = await GetAsync(url);
        status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body;
    }

    [Test]
    public async Task TheOverview_IsTheLivePicture()
    {
        var picture = await OkAsync("/sys/jobs/overview");

        picture["intervalSeconds"]!.GetValue<int>().ShouldBe(3);
        picture["counts"]!["waitingForSlot"]!.GetValue<int>().ShouldBe(1);
        picture["queues"]!.AsArray().Count.ShouldBe(4);
        picture["problems"]!.AsArray().Select(p => p!["rule"]!.GetValue<string>())
            .ShouldContain("queue-without-server");
    }

    [Test]
    public async Task TheEvents_StartWithAPicture_ForAnAdministratorOnly()
    {
        foreach (var (user, expected) in new[] { ((string?)null, 401), ("jobs-user", 403) })
        {
            using var refused = new HttpRequestMessage(HttpMethod.Get, "/sys/jobs/events");
            if (user != null) refused.AsUser(user);
            using var answer = await _client.SendAsync(refused);
            ((int)answer.StatusCode).ShouldBe(expected);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "/sys/jobs/events")
            .AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response =
            await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        string? line;
        do line = await reader.ReadLineAsync(timeout.Token);
        while (line != null && !line.StartsWith("event:", StringComparison.Ordinal));

        line.ShouldBe("event: snapshot");
        var data = (await reader.ReadLineAsync(timeout.Token))!;
        JsonNode.Parse(data["data: ".Length..])!["computedAt"].ShouldNotBeNull();
    }

    [Test]
    public async Task TheQueues_HaveTheSlotsInUseAndTheFiguresPerQueue()
    {
        var answer = await OkAsync("/sys/jobs/queues");

        // 2 unfinished tasks of one user, of which one waits: at half of the limit of 3 the user is listed, the
        // organization (10) is not
        answer["slots"]!.AsArray()
            .Select(s => (s!["scope"]!.GetValue<string>(), s["used"]!.GetValue<int>(), s["waiting"]!.GetValue<int>()))
            .ShouldBe([("server", 2, 1)]);
        answer["queues"]!.AsArray().Count.ShouldBeGreaterThanOrEqualTo(4);
    }

    [Test]
    public async Task TheFigures_AreServed_AndAnUnknownRangeIsRefused()
    {
        (await OkAsync("/sys/jobs/metrics?range=60m"))["buckets"]!.AsArray().Count.ShouldBe(60);
        (await OkAsync("/sys/jobs/metrics/top"))["failedTasks"]!.GetValue<int>().ShouldBe(1);

        (await OkAsync("/sys/jobs/failures"))["groups"]!.AsArray().ShouldHaveSingleItem()!["sampleTaskId"]!
            .GetValue<string>().ShouldBe("failed");

        foreach (var url in new[] { "/sys/jobs/metrics?range=1y", "/sys/jobs/failures?range=1h" })
        {
            var (status, problem) = await GetAsync(url);
            status.ShouldBe(HttpStatusCode.BadRequest, url);
            problem["errors"]!["range"].ShouldNotBeNull();
        }
    }

    [Test]
    public async Task TheSystemJobs_AreListed_AndAnUnknownValueIsRefused()
    {
        var page = await OkAsync("/sys/jobs/system");

        var job = page["items"]!.AsArray().ShouldHaveSingleItem()!;
        job["jobId"]!.GetValue<string>().ShouldBe(_failedJob);
        job["type"]!.GetValue<string>().ShouldBe("other");
        job["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["requeue", "delete"]);
        page["retention"]!["succeededSeconds"]!.GetValue<double>().ShouldBeGreaterThan(0);

        foreach (var (query, field) in new[] { ("state=Waiting", "state"), ("type=mail", "type"), ("from=-1", "from") })
        {
            var (status, problem) = await GetAsync("/sys/jobs/system?" + query);
            status.ShouldBe(HttpStatusCode.BadRequest, query);
            problem["errors"]![field].ShouldNotBeNull();
        }
    }

    [Test]
    public async Task TheDetailOfASystemJob_HasItsHistoryItsErrorAndItsConsole()
    {
        var job = await OkAsync("/sys/jobs/" + _failedJob);

        (job["kind"]!.GetValue<string>(), job["state"]!.GetValue<string>(), job["inHangfire"]!.GetValue<bool>())
            .ShouldBe(("system", "Failed", true));
        job["timelineSource"]!.GetValue<string>().ShouldBe("history");
        job["timeline"]!.AsArray().Select(s => s!["state"]!.GetValue<string>())
            .ShouldBe(["Enqueued", "Processing", "Failed"]);
        job["error"]!["message"]!.GetValue<string>().ShouldBe("the disk is full");
        job["error"]!["details"]!.GetValue<string>().ShouldContain(nameof(MonitoredJobs.Fail));
        job["console"]!.AsArray().Select(l => l!["text"]!.GetValue<string>()).ShouldBe(["about to fail"]);
        job["task"].ShouldBeNull();
    }

    [Test]
    public async Task TheDetailOfATaskHangfireNoLongerHas_ComesFromTheTaskHistory()
    {
        var job = await OkAsync("/sys/jobs/failed");

        (job["kind"]!.GetValue<string>(), job["name"]!.GetValue<string>(), job["inHangfire"]!.GetValue<bool>())
            .ShouldBe(("task", "zip", false));
        job["task"]!["taskId"]!.GetValue<string>().ShouldBe("failed");
        job["timelineSource"]!.GetValue<string>().ShouldBe("index");
        job["timeline"]!.AsArray()
            .Select(s => (s!["state"]!.GetValue<string>(), (int?)s["durationSeconds"]?.GetValue<double>()))
            .ShouldBe([("Created", 0), ("Waited", 1800), ("Processing", 1800), ("Failed", null)]);
        job["error"]!["message"]!.GetValue<string>().ShouldBe("The disk is full");
        job["error"]!["type"]!.GetValue<string>().ShouldBe("IOException");
        job["relations"]!.AsArray()
            .Select(r => (r!["relation"]!.GetValue<string>(), r["jobId"]!.GetValue<string>()))
            .ShouldBe([("parent", "parent"), ("child", "child"), ("sibling", "sibling")]);
        job["run"]!["attemptCount"]!.GetValue<int>().ShouldBe(2);
        job["run"]!["serverId"]!.GetValue<string>().ShouldBe("box:jobs:9");
        job["console"].ShouldBeNull();

        var (status, _) = await GetAsync("/sys/jobs/no-such-job");
        status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task TheRecurringJobsTheServersAndTheStorage_AreListed()
    {
        var recurring = (await OkAsync("/sys/jobs/recurring")).AsArray();
        recurring.Count.ShouldBe(12);
        recurring.ShouldAllBe(job => job!["status"]!.GetValue<string>() == "enabled");

        var servers = await OkAsync("/sys/jobs/servers");
        servers["machine"]!.GetValue<string>().ShouldBe(Environment.MachineName.ToLowerInvariant());
        // This host runs no jobs
        servers["budget"].ShouldBeNull();
        servers["hosts"]!.AsArray().ShouldBeEmpty();

        // An InMemory job storage has no tables to report
        var storage = await OkAsync("/sys/jobs/storage");
        storage["available"]!.GetValue<bool>().ShouldBeFalse();
        storage["tables"]!.AsArray().ShouldBeEmpty();
        storage["stateCounts"]!.AsArray().Select(c => c!["state"]!.GetValue<string>()).ShouldContain("Failed");
        storage["retention"]!["hangfireDays"].ShouldBeNull();
        storage["retention"]!["taskDays"]!.GetValue<int>().ShouldBe(60);
        storage["cleanups"]!.AsArray().Count.ShouldBe(5);
    }
}
