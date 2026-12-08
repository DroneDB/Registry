using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Shouldly;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

/// <summary>Indexing in the task state catalog, deduplication, active counts and quotas.</summary>
[TestFixture]
public class TaskStateCatalogTests
{
    private PublicationEnv _env = null!;
    private JobIndexQuery _query = null!;
    private static readonly DateTime Created = DateTime.UtcNow.AddMinutes(-3);

    [SetUp]
    public void SetUp()
    {
        _env = new PublicationEnv();
        _query = new JobIndexQuery(_env.Db);
    }

    [TearDown]
    public void TearDown() => _env.Dispose();

    [Test]
    public void Indexing_IsActive_AndInAll_ButNotTerminal()
    {
        TaskStateCatalog.Active.ShouldContain("Indexing");
        TaskStateCatalog.All.ShouldContain("Indexing");
        TaskStateCatalog.Terminal.ShouldNotContain("Indexing");
        TaskStateCatalog.IsTerminal("Indexing").ShouldBeFalse();
        TaskStateCatalog.Terminal.ShouldBe(["Succeeded", "Failed", "Deleted"]);
    }

    [Test]
    public void Catalog_StateNameMatchesTheIndexingState() => IndexingState.StateName.ShouldBe("Indexing");

    [Test]
    public void All_IsActiveThenTerminal_WithoutDuplicates()
    {
        TaskStateCatalog.All.ShouldBe(TaskStateCatalog.Active.Concat(TaskStateCatalog.Terminal).ToArray());
        TaskStateCatalog.All.Distinct().Count().ShouldBe(TaskStateCatalog.All.Length);
    }

    [Test]
    public async Task Dedup_ReturnsAnActiveIndexingRow()
    {
        var p = PublicationEnv.Payload(requestHash: "dedup-1");
        _env.SeedRow("11", Created, "Indexing", p);

        var found = await _query.FindDedupCandidateAsync("org", "ds", "build", "dedup-1", 24);

        found.ShouldNotBeNull();
        found!.JobId.ShouldBe("11");
        found.CurrentState.ShouldBe("Indexing");
    }

    [Test]
    public async Task Dedup_PrefersNewestAmongActiveRows_AndIgnoresFailedAndDeleted()
    {
        var p = PublicationEnv.Payload(requestHash: "dedup-2");
        _env.SeedRow("1", Created.AddMinutes(-30), "Failed", p);
        _env.SeedRow("2", Created.AddMinutes(-20), "Deleted", p);
        (await _query.FindDedupCandidateAsync("org", "ds", "build", "dedup-2", 24)).ShouldBeNull();

        _env.SeedRow("3", Created, "Indexing", p);
        (await _query.FindDedupCandidateAsync("org", "ds", "build", "dedup-2", 24))!.JobId.ShouldBe("3");
    }

    [Test]
    public async Task ActiveUserTaskCount_CountsIndexing_ScopedByOrgUserAndTool()
    {
        _env.SeedRow("1", Created, "Indexing", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("2", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-y"));
        _env.SeedRow("3", Created, "Succeeded", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("4", Created, "Indexing", PublicationEnv.Payload(org: "other", tool: "tool-x"));
        _env.SeedRow("5", Created, "Indexing", PublicationEnv.Payload(tool: "build"));

        (await _query.CountActiveUserTasksAsync()).ShouldBe(3);
        (await _query.CountActiveUserTasksAsync("org")).ShouldBe(2);
        (await _query.CountActiveUserTasksAsync(userId: "user-1", toolId: "tool-x")).ShouldBe(2);
        (await _query.CountActiveUserTasksAsync("org", toolId: "tool-y")).ShouldBe(1);
    }

    [Test]
    public async Task Quota_CountsIndexingTasks_GlobalAndPerTool()
    {
        _env.SeedRow("1", Created, "Indexing", PublicationEnv.Payload(tool: "import-file"));
        var request = new HeavyTaskSubmitRequest("org", "ds", "import-file", "1", null,
            System.Text.Json.JsonDocument.Parse("{}").RootElement, false, "user-1", null);
        var plan = new HeavyToolPlan(100, "import-file", null, null);

        HeavyTaskQuota Quota(Action<ProcessingPlatformSettings> configure)
        {
            var settings = new ProcessingPlatformSettings
            {
                MaxConcurrentTasksGlobal = 100, MaxConcurrentTasksPerOrg = 100, MaxQueuedTasksPerUser = 100,
                MaxConcurrentUrlImportsPerUser = 100
            };
            configure(settings);
            return new HeavyTaskQuota(_query, TestSettings.Options<ProcessingPlatformSettings>(Microsoft.Extensions.Options.Options.Create(new AppSettings { ProcessingPlatform = settings })));
        }

        (await Quota(_ => { }).EvaluateAsync(request, plan)).IsAllowed.ShouldBeTrue();
        (await Quota(s => s.MaxConcurrentTasksGlobal = 1).EvaluateAsync(request, plan)).IsAllowed.ShouldBeFalse();
        (await Quota(s => s.MaxConcurrentTasksPerOrg = 1).EvaluateAsync(request, plan)).IsAllowed.ShouldBeFalse();
        (await Quota(s => s.MaxQueuedTasksPerUser = 1).EvaluateAsync(request, plan)).IsAllowed.ShouldBeFalse();
        (await Quota(s => s.MaxConcurrentUrlImportsPerUser = 1).EvaluateAsync(request, plan)).IsAllowed.ShouldBeFalse();
    }

    // ---------------------------------------------------------------- the waiting state

    [Test]
    public void Waiting_IsActive_AndInAll_ButNotTerminal_AndNotASlot()
    {
        TaskStateCatalog.Active.ShouldContain("Waiting");
        TaskStateCatalog.All.ShouldContain("Waiting");
        TaskStateCatalog.IsTerminal("Waiting").ShouldBeFalse();
        TaskStateCatalog.Slot.ShouldNotContain("Waiting");
        WaitingState.StateName.ShouldBe("Waiting");
        new WaitingState().IsFinal.ShouldBeFalse();
        new WaitingState().Name.ShouldBe("Waiting");
        Enum.TryParse<Registry.Web.Services.Ports.JobStatus>("Waiting", out _).ShouldBeTrue(
            "the job store's state name reads as a status, not as Unknown (a lost job)");
    }

    [Test]
    public void Slot_IsTheActiveStatesButWaiting_InTheOrderOfTheLifecycle()
    {
        TaskStateCatalog.Slot.ShouldBe(TaskStateCatalog.Active.Where(s => s != "Waiting").ToArray());
        TaskStateCatalog.Slot.ShouldBe(["Created", "Indexing", "Enqueued", "Scheduled", "Processing"]);
        TaskStateCatalog.All.ShouldBe(
            ["Created", "Indexing", "Waiting", "Enqueued", "Scheduled", "Processing", "Succeeded", "Failed", "Deleted"]);
    }

    [Test]
    public async Task ActiveUserTaskCount_CountsAWaitingTask_ForTheGlobalOrgAndUserLimits()
    {
        _env.SeedRow("1", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("2", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-x"));

        (await _query.CountActiveUserTasksAsync()).ShouldBe(2);
        (await _query.CountActiveUserTasksAsync("org")).ShouldBe(2);
        (await _query.CountActiveUserTasksAsync(userId: "user-1")).ShouldBe(2);
    }

    [Test]
    public async Task TheUserQueueLimit_RefusesAtTheLimit_CountingTheWaitingTasks()
    {
        // Nineteen unfinished tasks of the user, most of them waiting: one more is accepted, then the twentieth is refused
        for (var i = 0; i < 3; i++)
            _env.SeedRow($"running-{i}", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-x"));
        for (var i = 0; i < 16; i++)
            _env.SeedRow($"waiting-{i}", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        var request = new HeavyTaskSubmitRequest("org", "ds", "tool-x", "1", null,
            System.Text.Json.JsonDocument.Parse("{}").RootElement, false, "user-1", null);
        var plan = new HeavyToolPlan(100, "tool-x", null, null);
        // The defaults: 3 slots, 20 unfinished tasks, and global and per-organization limits above them
        var quota = new HeavyTaskQuota(_query, Microsoft.Extensions.Options.Options.Create(new ProcessingPlatformSettings
        {
            MaxConcurrentTasksGlobal = 100, MaxConcurrentTasksPerOrg = 100
        }));

        (await quota.EvaluateAsync(request, plan)).IsAllowed.ShouldBeTrue("19 unfinished tasks: the limit is 20");

        _env.SeedRow("waiting-16", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        var refused = await quota.EvaluateAsync(request, plan);

        refused.IsAllowed.ShouldBeFalse("20 unfinished tasks, the waiting ones counted");
        refused.Code.ShouldBe(HeavyTaskQuotaCode.Exceeded);
    }

    [Test]
    public async Task TheSlotsOfAUser_CountTheSlotStates_AndListTheWaitingOnesOldestFirst()
    {
        _env.SeedRow("p1", Created, "Processing", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("e1", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("i1", Created, "Indexing", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("s1", Created, "Succeeded", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("b1", Created, "Enqueued", PublicationEnv.Payload(tool: "build"));
        _env.SeedRow("o1", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-x") with { UserId = "user-2" });
        // The order the tasks started waiting in, not the order they were created in
        _env.SeedRow("w-late", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("w-early", Created.AddMinutes(1), "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        SetLastStateChange("w-late", Created.AddMinutes(5));
        SetLastStateChange("w-early", Created.AddMinutes(2));

        var slots = await _query.GetUserSlotsAsync("user-1");

        slots.Occupied.ShouldBe(3);
        slots.Waiting.Select(w => w.JobId).ShouldBe(["w-early", "w-late"]);
        (await _query.GetUserSlotsAsync("user-1", exceptJobId: "p1")).Occupied.ShouldBe(2);
        (await _query.GetUserSlotsAsync("user-2")).Occupied.ShouldBe(1);
        (await _query.GetUserSlotsAsync("nobody")).Occupied.ShouldBe(0);
    }

    private void SetLastStateChange(string jobId, DateTime at)
    {
        using var db = new Registry.Web.Data.RegistryContext(_env.Options);
        db.JobIndices.Single(j => j.JobId == jobId).LastStateChangeUtc = at;
        db.SaveChanges();
    }

    [Test]
    public async Task TheUsersWithAWaitingTask_AreTheUsersOfTasksThatCountTowardTheLimits()
    {
        _env.SeedRow("1", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("2", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x"));
        _env.SeedRow("3", Created, "Waiting", PublicationEnv.Payload(tool: "tool-x") with { UserId = "user-2" });
        _env.SeedRow("4", Created, "Enqueued", PublicationEnv.Payload(tool: "tool-x") with { UserId = "user-3" });
        _env.SeedRow("5", Created, "Waiting", PublicationEnv.Payload(tool: "build") with { UserId = "user-4" });

        (await _query.GetUsersWithWaitingTasksAsync()).OrderBy(u => u).ShouldBe(["user-1", "user-2"]);
    }

    [TestCase("raster-export", "user-1", true)]
    [TestCase("build", "user-1", false)]
    [TestCase(null, "user-1", false)]
    [TestCase("raster-export", null, false)]
    [TestCase("raster-export", "", false)]
    [TestCase("raster-export", "auto-build-service", false)]
    public void UserTasks_AreTheTasksOfUsersOtherThanBuilds(string? toolId, string? userId, bool expected)
    {
        UserTasks.IsUserTask(toolId, userId).ShouldBe(expected);
    }
}
