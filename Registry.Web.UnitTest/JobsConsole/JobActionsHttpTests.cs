using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test.JobsConsole;

/// <summary>
/// What an administrator does with jobs through HTTP: <c>POST /sys/jobs/actions</c> and the "run now" of a recurring
/// job. A task cancelled or retried from the console ends as one cancelled or retried on the page of its dataset.
/// No job server runs in the test host, so a submitted task stays enqueued until an action changes it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class JobActionsHttpTests : IDisposable
{
    private const string Ds = "actions-ds";

    private readonly LogCapture _log = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _adminId = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(configureServices: services => services.AddSingleton<ILogEventSink>(_log),
            settings: new Dictionary<string, string>
            {
                ["AppSettings:CacheCleanupCron"] = "disabled",
                // The audit lines are information, below the default level
                ["Serilog:LevelSwitches:$controlSwitch"] = "Information"
            });
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.Is<EntryQuery>(q => !q.Recursive)))
            .Returns([]);
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        _adminId = (await users.FindByNameAsync(RegistryWebFactory.AdminUserName))!.Id;
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private IBackgroundJobClient Jobs => _factory.Services.GetRequiredService<IBackgroundJobClient>();

    private async Task<(HttpStatusCode Status, JsonNode Body)> SendAsync(HttpMethod method, string url,
        object? body = null, string user = RegistryWebFactory.AdminUserName)
    {
        using var request = new HttpRequestMessage(method, url);
        request.AsUser(user, isAdmin: user == RegistryWebFactory.AdminUserName);
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8,
                new MediaTypeHeaderValue("application/json"));
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
    }

    /// <summary>The results of one console action, in the order of the answer.</summary>
    private async Task<List<(string Id, string Result, string? Reason)>> ActAsync(string action, params string[] ids)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/sys/jobs/actions", new { action, ids });
        status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body["results"]!.AsArray().Select(r => (r!["id"]!.GetValue<string>(), r["result"]!.GetValue<string>(),
            r["reason"]?.GetValue<string>())).ToList();
    }

    // An organization and a dataset of their own user, with an archive the user may extract
    private async Task SeedDatasetAsync(string owner, string org)
    {
        var user = await _factory.CreateUserAsync(owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var organization = Seed.Organization(context, org, ownerId: user.Id, isPublic: false);
        var dataset = Seed.Dataset(context, organization, Ds);
        await context.SaveChangesAsync();

        var folder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(org, dataset.InternalRef)
            .DatasetFolderPath;
        Directory.CreateDirectory(folder);
        using (var file = File.Create(Path.Combine(folder, "flight.zip")))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("a.txt").Open())
            entry.Write("hello"u8);
        _factory.DdbWrapper.Setup(d => d.GetEntry(folder, "flight.zip"))
            .Returns(new Entry { Path = "flight.zip", Type = EntryType.Generic, Size = 300 });
        _factory.DdbWrapper.Setup(d => d.GetEntry(folder, It.Is<string>(p => p != "flight.zip"))).Returns((Entry?)null);
    }

    private async Task<string> SubmitAsync(string owner, string org, string destPath)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, $"/orgs/{org}/ds/{Ds}/tasks",
            new { toolId = "archive-extract", @params = new { sourcePath = "flight.zip", destPath } }, owner);
        status.ShouldBe(HttpStatusCode.Accepted, body.ToJsonString());
        return body["taskId"]!.GetValue<string>();
    }

    private JobIndex Row(string jobId)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<RegistryContext>().JobIndices.AsNoTracking()
            .Single(x => x.JobId == jobId);
    }

    private async Task AddRowsAsync(params JobIndex[] rows)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        context.JobIndices.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private static JobIndex TaskRow(string jobId, string state) => new()
    {
        JobId = jobId, OrgSlug = "gone", DsSlug = "gone", ToolId = "zip", ToolVersion = "1", CurrentState = state,
        CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow
    };

    private string? HangfireState(string jobId)
    {
        using var connection = _factory.Services.GetRequiredService<JobStorage>().GetConnection();
        return connection.GetStateData(jobId)?.Name;
    }

    private static string? WriteState(JobIndex row) =>
        row.WriteRecordJson == null ? null : JsonNode.Parse(row.WriteRecordJson)!["state"]!.GetValue<string>();

    [TestCase(false, TestName = "Task_FromTheDatasetPage")]
    [TestCase(true, TestName = "Task_FromTheConsole")]
    public async Task ACancelAndARetry_HaveTheSameEffects_FromEitherPlace(bool console)
    {
        var owner = console ? "actions-console" : "actions-dataset";
        var org = owner + "-org";
        await SeedDatasetAsync(owner, org);
        // The user runs 3 tasks at once: the fourth waits
        var ids = new List<string>();
        for (var i = 0; i < 4; i++)
            ids.Add(await SubmitAsync(owner, org, "out-" + i));
        Row(ids[3]).CurrentState.ShouldBe("Waiting");

        async Task ActOnAsync(string action, string id)
        {
            if (console)
            {
                (await ActAsync(action, id)).ShouldBe([(id, "done", null)]);
                return;
            }

            var (method, url) = action == "cancel"
                ? (HttpMethod.Delete, $"/orgs/{org}/ds/{Ds}/tasks/{id}")
                : (HttpMethod.Post, $"/orgs/{org}/ds/{Ds}/tasks/{id}/retry");
            var (status, body) = await SendAsync(method, url);
            status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        }

        await ActOnAsync("cancel", ids[0]);

        var cancelled = Row(ids[0]);
        (cancelled.CurrentState, cancelled.CancelledBy, WriteState(cancelled), HangfireState(ids[0]))
            .ShouldBe(("Deleted", _adminId, "rolledBack", "Deleted"));
        Row(ids[3]).CurrentState.ShouldBe("Enqueued", "the cancel freed a slot of the user");

        // The second task fails: its slot goes to a fifth one, so a retry finds the user at the limit again
        var fifth = await SubmitAsync(owner, org, "out-4");
        Jobs.ChangeState(ids[1], new FailedState(new InvalidOperationException("boom")), EnqueuedState.StateName)
            .ShouldBeTrue();
        Row(ids[1]).CurrentState.ShouldBe("Failed");
        Row(fifth).CurrentState.ShouldBe("Enqueued");

        await ActOnAsync("retry", ids[1]);

        var retried = Row(ids[1]);
        (retried.CurrentState, retried.ErrorType, retried.FailedAtUtc, WriteState(retried), HangfireState(ids[1]))
            .ShouldBe(("Waiting", null, null, "open", "Waiting"));
    }

    [Test]
    public async Task EveryKindOfJob_RefusesWhatDoesNotApplyToIt_AndDoesTheRest()
    {
        var failed = Jobs.Create(() => MonitoredJobs.Fail(null), new FailedState(new TimeoutException()));
        var queued = Jobs.Create(() => MonitoredJobs.Say(null), new EnqueuedState());
        var done = Jobs.Create(() => MonitoredJobs.Say(null), new SucceededState(null, 0, 0));
        // A system job that waits for its retry
        var retrying = Jobs.Schedule(() => MonitoredJobs.Say(null), TimeSpan.FromDays(1));
        // A build whose task history entry is gone
        var orphan = Jobs.Create<DdbJobs>(j => j.Build("o", Guid.Empty, "a.tif", false, null),
            new FailedState(new TimeoutException()));
        // A failed task of a dataset that a rescan holds: its dataset page refuses the retry
        var held = TaskRow("held", "Failed");
        var rescan = TaskRow("rescan", "Processing");
        (held.DsSlug, rescan.DsSlug, rescan.ToolId) = ("busy", "busy", "rescan-index");
        await AddRowsAsync(TaskRow("ended", "Succeeded"), TaskRow("running", "Processing"), held, rescan);

        (await ActAsync("cancel", failed, "nothing", "ended")).Select(r => r.Reason).ShouldBe([
            JobActionExecutor.SystemOnlyMessage, JobActionExecutor.UnknownJobMessage,
            "Cannot find dataset gone in organization gone"
        ]);
        (await ActAsync("retry", queued, "held")).Select(r => r.Reason).ShouldBe([
            JobActionExecutor.SystemOnlyMessage,
            "Dataset 'gone/busy' is rescanning: it can only be deleted until the rescan ends"
        ]);
        (await ActAsync("delete", "running", orphan, done)).Select(r => r.Reason).ShouldBe([
            JobActionExecutor.NotEndedMessage, JobActionExecutor.OrphanTaskMessage,
            "A job in state Succeeded can not be deleted"
        ]);

        // Ids named twice are acted on once
        (await ActAsync("requeue", "ended", queued, orphan, failed, failed, retrying)).ShouldBe([
            ("ended", "refused", JobActionExecutor.TaskRequeueMessage),
            (queued, "refused", "A job in state Enqueued can not be requeued"),
            (orphan, "refused", JobActionExecutor.OrphanTaskMessage),
            (failed, "done", null),
            (retrying, "done", null)
        ]);
        HangfireState(failed).ShouldBe("Enqueued");
        HangfireState(retrying).ShouldBe("Enqueued");

        (await ActAsync("delete", "ended", queued)).Select(r => r.Result).ShouldBe(["done", "done"]);
        HangfireState(queued).ShouldBe("Deleted");

        _log.Records.Select(r => r.Message).ShouldContain(message =>
            message.Contains(_adminId) && message.Contains("requeue") && message.Contains(failed) &&
            message.EndsWith("\"done\"", StringComparison.Ordinal));
        _log.Records.Count(r => r.Category.EndsWith(nameof(JobActionsService), StringComparison.Ordinal) &&
                                r.Message.Contains(orphan)).ShouldBe(2);
    }

    /// <summary>Records the states a job is moved to, as the filters of the application see them.</summary>
    private sealed class Elections : JobFilterAttribute, Hangfire.States.IElectStateFilter
    {
        public List<(string JobId, string State)> Seen { get; } = [];

        public void OnStateElection(ElectStateContext context) =>
            Seen.Add((context.BackgroundJob.Id, context.CandidateState.Name));
    }

    [Test]
    public async Task TheRequeueOfASystemJob_GoesThroughTheStateFilters()
    {
        var job = Jobs.Create(() => MonitoredJobs.Fail(null), new FailedState(new TimeoutException()));
        var filter = new Elections();
        GlobalJobFilters.Filters.Add(filter);
        try
        {
            (await ActAsync("requeue", job)).ShouldBe([(job, "done", null)]);
        }
        finally
        {
            GlobalJobFilters.Filters.Remove(filter);
        }

        filter.Seen.ShouldBe([(job, "Enqueued")]);
    }

    [Test]
    public async Task AWriteThatFails_RefusesItsJobOnly_AndSaysNothingOfTheServer()
    {
        await AddRowsAsync(TaskRow("stuck", "Failed"), TaskRow("fine", "Failed"));
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RegistryContext>().Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER keep_stuck BEFORE DELETE ON JobIndices WHEN OLD.JobId = 'stuck' " +
                "BEGIN SELECT RAISE(ABORT, 'no'); END");

        (await ActAsync("delete", "stuck", "fine")).ShouldBe([
            ("stuck", "refused", JobActionsService.FailedMessage), ("fine", "done", null)
        ]);
    }

    [TestCase("""{"action":"pause","ids":["a"]}""", "action")]
    [TestCase("""{"ids":["a"]}""", "action")]
    [TestCase("""{"action":"delete"}""", "ids")]
    [TestCase("""{"action":"delete","ids":[]}""", "ids")]
    [TestCase("""{"action":"delete","ids":["a",null]}""", "ids")]
    [TestCase("""{"action":"delete","ids":["1","2","3","4","5","6","7","8","9","10","11","12","13","14","15","16","17","18","19","20","21"]}""", "ids")]
    public async Task ARequestThatIsNoAction_Is400OnItsField(string json, string field)
    {
        var (status, problem) = await SendAsync(HttpMethod.Post, "/sys/jobs/actions", JsonNode.Parse(json));

        status.ShouldBe(HttpStatusCode.BadRequest, problem.ToJsonString());
        problem["errors"]![field].ShouldNotBeNull();
    }

    [Test]
    public async Task RunNow_StartsARunOfARecurringJobThatIsSwitchedOn()
    {
        var (status, body) = await SendAsync(HttpMethod.Post,
            $"/sys/jobs/recurring/{RecurringJobIds.CleanupOldJobIndices}/trigger");

        status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        var run = body["jobId"]!.GetValue<string>();
        HangfireState(run).ShouldBe("Enqueued");
        _log.Records.Select(r => r.Message).ShouldContain(message =>
            message.Contains(_adminId) && message.Contains(RecurringJobIds.CleanupOldJobIndices) &&
            message.Contains("done"));
    }

    // Unknown to the application, a recurring job it does not own, one switched off, one the storage lost, one whose
    // stored schedule can not be read
    [TestCase("no-such-job", HttpStatusCode.NotFound)]
    [TestCase("foreign", HttpStatusCode.NotFound)]
    [TestCase(RecurringJobIds.CleanupCache, HttpStatusCode.NotFound)]
    [TestCase(RecurringJobIds.IndexReconciliation, HttpStatusCode.Conflict)]
    [TestCase(RecurringJobIds.CleanupOrphanedDatasets, HttpStatusCode.Conflict)]
    public async Task RunNow_IsRefused_ForAJobThatCanNotRun(string id, HttpStatusCode expected)
    {
        var manager = _factory.Services.GetRequiredService<IRecurringJobManager>();
        if (id == "foreign")
            manager.AddOrUpdate("foreign", () => MonitoredJobs.Say(null), "0 3 * * *");
        if (id == RecurringJobIds.IndexReconciliation)
            manager.RemoveIfExists(id);
        if (id == RecurringJobIds.CleanupOrphanedDatasets)
        {
            using var connection = _factory.Services.GetRequiredService<JobStorage>().GetConnection();
            connection.SetRangeInHash("recurring-job:" + id, new Dictionary<string, string> { ["Cron"] = "nonsense" });
        }

        var (status, body) = await SendAsync(HttpMethod.Post, $"/sys/jobs/recurring/{id}/trigger");

        status.ShouldBe(expected, body.ToJsonString());
    }
}
