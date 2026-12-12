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
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The Retry of the admin task list (<c>GET /sys/tasks</c>) follows the rule of the task lists of a dataset and of the
/// retry itself: a failed task whose write record is committed is not retried, unless its tool runs again after its
/// commit (a rescan, which scans again and commits again).
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~AdminTasksRetryActionHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class AdminTasksRetryActionHttpTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Committed = new TaskWriteRecord { State = TaskWriteState.Committed }.ToJson();

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        void Add(string id, string tool, string? writeRecord) =>
            context.JobIndices.Add(new JobIndex
            {
                JobId = id, OrgSlug = "adminretry", DsSlug = "ds", ToolId = tool, ToolVersion = "1",
                CurrentState = "Failed", CreatedAtUtc = T0, LastStateChangeUtc = T0, WriteRecordJson = writeRecord
            });
        Add("rescan-committed", HeavyToolIds.RescanIndex, Committed);
        Add("rescan-entries-committed", HeavyToolIds.RescanEntries, Committed);
        Add("import-committed", "import-file", Committed);
        Add("import-open", "import-file", null);
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<string[]> ActionsOfAsync(string taskId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/sys/tasks?take=200")
            .AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var response = await _client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var row = body["items"]!.AsArray().Single(i => i!["taskId"]!.GetValue<string>() == taskId)!;
        return [.. row["actions"]!.AsArray().Select(a => a!.GetValue<string>())];
    }

    [TestCase("rescan-committed")]
    [TestCase("rescan-entries-committed")]
    public async Task AFailedRescanWhoseScanWasCommitted_OffersRetry(string taskId) =>
        (await ActionsOfAsync(taskId)).ShouldBe(["viewLog", "retry", "delete"]);

    [Test]
    public async Task AFailedTaskThatAddedFiles_AfterItsCommit_OffersNoRetry() =>
        (await ActionsOfAsync("import-committed")).ShouldBe(["viewLog", "delete"]);

    [Test]
    public async Task AFailedTaskThatAddedFiles_BeforeItsCommit_OffersRetry() =>
        (await ActionsOfAsync("import-open")).ShouldBe(["viewLog", "retry", "delete"]);
}
