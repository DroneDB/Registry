using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Through HTTP on <see cref="RegistryWebFactory"/>, <c>DELETE /orgs/{o}/ds/{d}/tasks/{id}</c>: a task whose write record
/// is committed (it published its result, and may be deleting its inputs) cannot be cancelled, and the answer is a 409
/// with noRetry (a cancel of an ended task is a 400); the task and its record stay as they are. A rescan commits at the end of
/// its scan, and the build of an entry when libddb publishes its output, so the cancel that comes after it is refused the
/// same way and the task is not reported cancelled.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskCancelHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TaskCancelHttpTests : IDisposable
{
    private const string Owner = "taskcancelhttpowner";
    private const string Org = "taskcancelhttp-org";
    private const string Ds = "taskcancelhttp-ds";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id);
        Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task SeedTaskAsync(string jobId, string state, string? writeRecord, string toolId = "merge-multispectral")
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        context.JobIndices.Add(new JobIndex
        {
            JobId = jobId, OrgSlug = Org, DsSlug = Ds, ToolId = toolId, ToolVersion = "1",
            CurrentState = state, CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow,
            WriteRecordJson = writeRecord
        });
        await context.SaveChangesAsync();
    }

    private async Task<JobIndex> RowAsync(string jobId)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        return await context.JobIndices.AsNoTracking().SingleAsync(j => j.JobId == jobId);
    }

    private async Task<(int Status, JsonObject? Problem)> CancelAsync(string jobId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{Org}/ds/{Ds}/tasks/{jobId}");
        using var response = await _client.SendAsync(request.AsUser(Owner));
        var body = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body) as JsonObject);
    }

    [Test]
    public async Task ACommittedTask_Is409_AndKeepsRunning()
    {
        var committed = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson();
        await SeedTaskAsync("committed-merge", "Processing", committed);

        var (status, problem) = await CancelAsync("committed-merge");

        status.ShouldBe(StatusCodes.Status409Conflict);
        problem.ShouldNotBeNull()["detail"]!.GetValue<string>().ShouldBe(TaskLifecycle.CommittedMessage);
        problem["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        var row = await RowAsync("committed-merge");
        row.CurrentState.ShouldBe("Processing");
        row.WriteRecordJson.ShouldBe(committed);
    }

    [Test]
    public async Task AnEndedTask_Is400_Too()
    {
        await SeedTaskAsync("ended-merge", "Succeeded", new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson());

        var (status, problem) = await CancelAsync("ended-merge");

        status.ShouldBe(StatusCodes.Status400BadRequest);
        problem.ShouldNotBeNull()["detail"]!.GetValue<string>().ShouldContain("already ended");
        (await RowAsync("ended-merge")).CurrentState.ShouldBe("Succeeded");
    }

    [TestCase("rescan-index")]
    [TestCase("rescan-entries")]
    public async Task ARescanThatHasScannedItsIndex_IsRefusedAs409_AndIsNotReportedCancelled(string toolId)
    {
        var committed = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson();
        await SeedTaskAsync("scanned-" + toolId, "Processing", committed, toolId);

        var (status, problem) = await CancelAsync("scanned-" + toolId);

        status.ShouldBe(StatusCodes.Status409Conflict);
        problem.ShouldNotBeNull()["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        var row = await RowAsync("scanned-" + toolId);
        row.CurrentState.ShouldBe("Processing");
        row.DeletedAtUtc.ShouldBeNull();
        row.WriteRecordJson.ShouldBe(committed);
    }

    [Test]
    public async Task ARescanThatIsStillScanning_IsCancelled()
    {
        await SeedTaskAsync("scanning-rescan", "Processing", null, "rescan-index");

        var (status, problem) = await CancelAsync("scanning-rescan");

        status.ShouldBe(StatusCodes.Status200OK, problem?.ToJsonString());
        (await RowAsync("scanning-rescan")).CurrentState.ShouldBe("Deleted");
    }

    [Test]
    public async Task AFinishedRescan_StaysSucceeded_WhenItIsCancelled()
    {
        await SeedTaskAsync("finished-rescan", "Succeeded", new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson(),
            "rescan-index");

        var (status, _) = await CancelAsync("finished-rescan");

        status.ShouldBe(StatusCodes.Status400BadRequest);
        (await RowAsync("finished-rescan")).CurrentState.ShouldBe("Succeeded");
    }

    // ---- The build of an entry commits when libddb publishes its output ----

    // A build job of the entry, run in the factory's services, whose fake libddb reports its phases and calls
    // `atPublish` between the publish of its output and its last report: the moment a cancel used to win
    private async Task<(Exception? Error, bool Published, List<string?> Phases)> RunBuildAsync(string jobId,
        Func<Task> beforePublish, Func<Task> atPublish)
    {
        var published = false;
        var phases = new List<string?>();
        var ddb = new Mock<IDDB>();
        ddb.SetupGet(d => d.DatasetFolderPath).Returns(System.IO.Path.GetTempPath());
        ddb.Setup(d => d.EntryExists(It.IsAny<string>())).Returns(true);
        ddb.Setup(d => d.BuildWithProgress("ortho.tif", false, null, It.IsAny<Action<double, string?>>()))
            .Callback<string?, bool, BuildOptions?, Action<double, string?>>((_, _, _, report) =>
            {
                report(-1, "georaster");
                beforePublish().GetAwaiter().GetResult();
                // libddb stops at this report when the observer refuses it, before anything is published
                report(0.9, Registry.Web.Services.Jobs.BuildProgress.Publishing);
                published = true;
                atPublish().GetAwaiter().GetResult();
                report(1, null);
            });

        var job = new Hangfire.BackgroundJob(jobId,
            Hangfire.Common.Job.FromExpression<Registry.Web.Services.Jobs.HealthCheckJob>(j => j.Ping(null)), DateTime.UtcNow);
        var context = new Hangfire.Server.PerformContext(null, Mock.Of<Hangfire.Storage.IStorageConnection>(), job,
            Mock.Of<Hangfire.IJobCancellationToken>());
        var progress = new Progress<Registry.Web.Services.HeavyTasks.Models.HeavyToolProgress>(p =>
        {
            lock (phases)
                phases.Add(p.Phase);
        });

        using var scope = _factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<Registry.Web.Services.Jobs.DdbJobs>();
        var error = await Task.Run(() =>
        {
            try
            {
                jobs.BuildNow(ddb.Object, "ortho.tif", false, context, progress: progress);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        });
        return (error, published, phases);
    }

    // A cancel that lands after the build published its output (the built file exists) used to end the task cancelled
    // "at 100 % done": the build commits when libddb reports that it publishes, so the cancel is refused as the cancel
    // of a finished task, and the build ends with its output and its commit
    [Test]
    public async Task ACancelAfterTheBuildPublishedItsOutput_Is409_AndTheBuildEndsWithIt()
    {
        await SeedTaskAsync("published-build", "Processing", new TaskWriteRecord().ToJson(), "build");
        (int Status, JsonObject? Problem) cancel = default;

        var (error, published, _) = await RunBuildAsync("published-build", () => Task.CompletedTask,
            async () => cancel = await CancelAsync("published-build"));

        cancel.Status.ShouldBe(StatusCodes.Status409Conflict, cancel.Problem?.ToJsonString());
        cancel.Problem.ShouldNotBeNull()["detail"]!.GetValue<string>().ShouldBe(TaskLifecycle.CommittedMessage);
        cancel.Problem["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        error.ShouldBeNull();
        published.ShouldBeTrue();
        var row = await RowAsync("published-build");
        row.CurrentState.ShouldBe("Processing");
        row.DeletedAtUtc.ShouldBeNull();
        row.CancelledBy.ShouldBeNull();
        TaskWriteRecord.IsCommitted(row.WriteRecordJson).ShouldBeTrue();
    }

    // A cancel that lands before the build publishes: the commit is refused, libddb stops at the report and nothing is
    // published; the task is cancelled, and the build leaves no record behind
    [Test]
    public async Task ACancelBeforeTheBuildPublishes_StopsItBeforeThePublish()
    {
        await SeedTaskAsync("cancelled-build", "Processing", new TaskWriteRecord().ToJson(), "build");
        (int Status, JsonObject? Problem) cancel = default;

        var (error, published, phases) = await RunBuildAsync("cancelled-build",
            async () => cancel = await CancelAsync("cancelled-build"), () => Task.CompletedTask);

        cancel.Status.ShouldBe(StatusCodes.Status200OK, cancel.Problem?.ToJsonString());
        error.ShouldBeOfType<TaskWriteRecordClosedException>();
        published.ShouldBeFalse();
        phases.ShouldNotContain(Registry.Web.Services.Jobs.BuildProgress.Publishing);
        var row = await RowAsync("cancelled-build");
        row.CurrentState.ShouldBe("Deleted");
        row.WriteRecordJson.ShouldBeNull();
    }

    // A build that ends without publishing (libddb deferred it: files are missing) has no commit and keeps no record
    [Test]
    public async Task ABuildThatPublishesNothing_KeepsNoRecord()
    {
        await SeedTaskAsync("deferred-build", "Processing", new TaskWriteRecord().ToJson(), "build");
        var ddb = new Mock<IDDB>();
        ddb.SetupGet(d => d.DatasetFolderPath).Returns(System.IO.Path.GetTempPath());
        ddb.Setup(d => d.BuildWithProgress("ortho.tif", false, null, It.IsAny<Action<double, string?>>()))
            .Callback<string?, bool, BuildOptions?, Action<double, string?>>((_, _, _, report) => report(-1, "georaster"));
        var job = new Hangfire.BackgroundJob("deferred-build",
            Hangfire.Common.Job.FromExpression<Registry.Web.Services.Jobs.HealthCheckJob>(j => j.Ping(null)), DateTime.UtcNow);
        var context = new Hangfire.Server.PerformContext(null, Mock.Of<Hangfire.Storage.IStorageConnection>(), job,
            Mock.Of<Hangfire.IJobCancellationToken>());

        using (var scope = _factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<Registry.Web.Services.Jobs.DdbJobs>().BuildNow(ddb.Object, "ortho.tif",
                false, context, progress: new Progress<Registry.Web.Services.HeavyTasks.Models.HeavyToolProgress>());

        (await RowAsync("deferred-build")).WriteRecordJson.ShouldBeNull();
    }
}
