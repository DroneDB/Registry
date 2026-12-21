using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Processing;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The submit checks of every tool in <see cref="HeavyTaskRunner.CheckSubmitAsync"/> (FR-XC-25, D-013), with two
/// tools that declare their paths: an output that is an input (400, before the tool's validation), the deduplication
/// (a second submit gets the first task's id, even though that task writes the output), an output that an unfinished
/// task of the dataset writes (409, the task's own record excluded), the quota, the submit lock (a busy lock is a 503
/// with Retry-After) and the task record of the enqueue (the output paths and the label).
/// </summary>
[TestFixture]
public class HeavyTaskRunnerTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    private Mock<IJobIndexQuery> _index = null!;
    private Mock<IBackgroundJobsProcessor> _processor = null!;
    private InMemoryStorage _storage = null!;
    private List<IndexPayload> _enqueued = null!;
    private ProcessingPlatformSettings _settings = null!;
    private Dictionary<string, IHeavyTool> _tools = null!;
    private Mock<IStorageQuota> _ownerStorage = null!;
    private IDDB _dataset = null!;

    [SetUp]
    public void SetUp()
    {
        _storage = new InMemoryStorage();
        _dataset = Mock.Of<IDDB>();
        _enqueued = [];
        _settings = new ProcessingPlatformSettings { DedupEnabled = true };

        _index = new Mock<IJobIndexQuery>();
        _index.Setup(q => q.GetActiveOutputsAsync(Org, Ds, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _processor = new Mock<IBackgroundJobsProcessor>();
        _processor
            .Setup(p => p.EnqueueIndexed(It.IsAny<Expression<Func<HeavyTaskJobWrapper, Task>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Func<HeavyTaskJobWrapper, Task>>, IndexPayload>((_, p) => _enqueued.Add(p))
            .Returns(() => "task-" + _enqueued.Count);

        // The storage of the owner of the organization: no limit unless a test sets what is left (FR-XC-26)
        _ownerStorage = new Mock<IStorageQuota>();
        _ownerStorage.Setup(q => q.OwnerIdOfAsync(Org, It.IsAny<CancellationToken>())).ReturnsAsync("owner-1");

        _tools = new Dictionary<string, IHeavyTool>
        {
            ["writer"] = new PathTool("writer"),
            ["other"] = new PathTool("other")
        };
    }

    [TearDown]
    public void TearDown() => _storage.Dispose();

    // ---- The two tools: they read "input" and write "output", and validate as told ----

    private sealed class PathTool(string id, Func<Exception?>? validation = null, bool producesArtifact = false,
        Action<IHeavyToolValidationContext>? seen = null, bool addsDatasetFiles = false, long? estimate = 10,
        string? storageOrganization = null, long replaced = 0, string inputSchema = "{}")
        : HeavyToolBase<PathTool.P>
    {
        public sealed record P(string? Input, string? Output);

        public int Validations { get; private set; }

        public override string Id => id;
        public override string Version => "1";
        public override string Title => id;
        public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;
        public override bool ProducesArtifact => producesArtifact;
        public override bool AddsDatasetFiles => addsDatasetFiles;

        public override string StorageOrganization(HeavyToolRequest request) => storageOrganization ?? request.OrgSlug;
        public override JsonDocument InputSchema { get; } = JsonDocument.Parse(inputSchema);

        protected override P ReadParams(ToolParameters p) => new(p.Text("input"), p.Text("output"));

        protected override Task ValidateAsync(HeavyToolRequest request, P p, IHeavyToolValidationContext ctx,
            CancellationToken ct)
        {
            Validations++;
            seen?.Invoke(ctx);
            if (validation?.Invoke() is { } error)
                throw error;
            return Task.CompletedTask;
        }

        protected override HeavyToolPlan Plan(HeavyToolRequest request, P p, IHeavyToolValidationContext ctx) =>
            new(estimate, id, null, null, ReplacedBytes: replaced);

        protected override Task<HeavyToolArtifact?> ExecuteAsync(HeavyToolRequest request, P p,
            IHeavyToolExecutionContext ctx, IProgress<HeavyToolProgress> progress, CancellationToken ct) =>
            Task.FromResult<HeavyToolArtifact?>(null);

        protected override IReadOnlyList<string> InputPaths(P p) => p.Input is null ? [] : [TestPaths.Policy.Normalize(p.Input)];

        protected override IReadOnlyList<string> OutputPaths(P p) =>
            p.Output is null ? [] : [TestPaths.Policy.Normalize(p.Output)];

        protected override string? Label(P p) => p.Output is null ? null : "→ " + p.Output;
    }

    private HeavyTaskRunner Runner(HeavyTaskSubmitLock? submitLock = null, IJobIndexQuery? quotaIndex = null)
    {
        var registry = new Mock<IHeavyToolRegistry>();
        registry.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns<string, string?>((tool, _) => _tools.GetValueOrDefault(tool));

        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        var datasets = new Mock<IDatasetResolver>();
        datasets.Setup(d => d.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dataset);
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, dataset.InternalRef)).Returns(_dataset);

        var options = TestSettings.Options<ProcessingPlatformSettings>(
            Microsoft.Extensions.Options.Options.Create(new AppSettings { ProcessingPlatform = _settings }));

        var admission = new HeavyTaskAdmissionChecks(new HeavyTaskDedup(_index.Object, options), _index.Object,
            _ownerStorage.Object, new HeavyTaskQuota(quotaIndex ?? _index.Object, options),
            new UserNodeAccess(new UserNodeAvailability(options), options, Mock.Of<IAuthManager>()),
            NullLogger<HeavyTaskAdmissionChecks>.Instance);
        return new HeavyTaskRunner(registry.Object, datasets.Object, ddbManager.Object, admission,
            submitLock ?? new HeavyTaskSubmitLock(_storage), _processor.Object, NullLogger<HeavyTaskRunner>.Instance);
    }

    private static HeavyTaskSubmitRequest Submit(string tool, string? input, string? output, string? user = "user") =>
        new(Org, Ds, tool, null, null, JsonSerializer.SerializeToElement(new { input, output }), false, user, null);

    private void ActiveTask(string jobId, string tool, params string[] outputs) =>
        _index.Setup(q => q.GetActiveOutputsAsync(Org, Ds, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ActiveTaskOutputs(jobId, tool, outputs)]);

    // A task of the same request in the history: an unfinished one is also found by the active-only lookup
    private void Duplicate(string tool, string jobId, string state = "Processing")
    {
        var row = new JobIndex { JobId = jobId, ToolId = tool, CurrentState = state };
        _index.Setup(q => q.FindDedupCandidateAsync(Org, Ds, tool, It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<TaskOwnerScope?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(row);
        _index.Setup(q => q.FindActiveDedupCandidateAsync(Org, Ds, tool, It.IsAny<string>(), It.IsAny<TaskOwnerScope?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(state == "Succeeded" ? null : row);
    }

    // ---- Output is an input ----

    [Test]
    public async Task OutputThatIsAnInput_Is400_BeforeTheToolValidation()
    {
        // The tool would refuse the output as an existing file (409): the runner answers first, with the 400 of D-040
        var tool = new PathTool("writer", () => new NameClashException("bands/b1.tif"));
        _tools["writer"] = tool;

        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            Runner().SubmitAsync(Submit("writer", "bands/b1.tif", "Bands/B1.TIF")));

        ex.Message.ShouldBe("The output 'Bands/B1.TIF' is also one of the input files: choose another output path.");
        ex.StatusCode.ShouldBe(400);
        tool.Validations.ShouldBe(0);
        _enqueued.ShouldBeEmpty();
    }

    // ---- Deduplication ----

    [Test]
    public async Task DuplicateSubmit_ReturnsTheExistingTask_EvenThoughThatTaskWritesTheOutput()
    {
        Duplicate("writer", "first");
        ActiveTask("first", "writer", "out/a.tif");

        var result = await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        result.TaskId.ShouldBe("first");
        result.Deduplicated.ShouldBeTrue();
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task ASucceededTaskOfAToolThatWritesTheDataset_IsNotReused_ANewTaskStarts()
    {
        // A merge that succeeded, whose output the user deleted: the same submit runs again (FR-PRC-02)
        Duplicate("writer", "done", state: "Succeeded");

        var result = await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        result.Deduplicated.ShouldBeFalse();
        result.TaskId.ShouldBe("task-1");
        _enqueued.Count.ShouldBe(1);
    }

    [Test]
    public async Task ASucceededTaskOfAToolThatProducesAnArtifact_IsReused()
    {
        _tools["export"] = new PathTool("export", producesArtifact: true);
        Duplicate("export", "done", state: "Succeeded");

        var result = await Runner().SubmitAsync(Submit("export", "in.tif", null));

        result.TaskId.ShouldBe("done");
        result.Deduplicated.ShouldBeTrue();
        _enqueued.ShouldBeEmpty();
        _index.Verify(q => q.FindActiveDedupCandidateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<TaskOwnerScope?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // An earlier task queued with requestHash: the index finds it for that hash only
    private void EarlierTaskOf(string tool, string jobId, string requestHash) =>
        _index.Setup(q => q.FindDedupCandidateAsync(Org, Ds, tool, requestHash, It.IsAny<int>(),
                It.IsAny<TaskOwnerScope?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobIndex { JobId = jobId, ToolId = tool, CurrentState = "Succeeded" });

    private static HeavyTaskSubmitRequest SubmitOf(string tool, string path) =>
        new(Org, Ds, tool, null, path, JsonSerializer.SerializeToElement(new { interval = 1 }), false, "user", null);

    [Test]
    public async Task TheSameRequestForAnotherFile_IsANewTask_TheSameFileGetsTheEarlierTask()
    {
        // The contours of dtm.tif, then of dtm.original.tif with the same options: the second got the lines of the first
        _tools["export"] = new PathTool("export", producesArtifact: true);
        await Runner().SubmitAsync(SubmitOf("export", "odm_dem/dtm.tif"));
        EarlierTaskOf("export", "task-1", _enqueued.ShouldHaveSingleItem().RequestHash!);

        var other = await Runner().SubmitAsync(SubmitOf("export", "odm_dem/dtm.original.tif"));
        var same = await Runner().SubmitAsync(SubmitOf("export", "odm_dem/dtm.tif"));

        other.Deduplicated.ShouldBeFalse();
        other.TaskId.ShouldBe("task-2");
        same.Deduplicated.ShouldBeTrue();
        same.TaskId.ShouldBe("task-1");
    }

    [Test]
    public async Task AFileReplacedAtTheSamePath_IsANewTask()
    {
        // A file uploaded again at its path within the lookback: its task does not reuse the result of the old content
        _tools["export"] = new PathTool("export", producesArtifact: true);
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.GetEntry("dem.tif")).Returns(new Registry.Ports.DroneDB.Entry { Path = "dem.tif", Hash = "old" });
        _dataset = ddb.Object;
        await Runner().SubmitAsync(SubmitOf("export", "dem.tif"));
        EarlierTaskOf("export", "task-1", _enqueued.ShouldHaveSingleItem().RequestHash!);

        ddb.Setup(d => d.GetEntry("dem.tif")).Returns(new Registry.Ports.DroneDB.Entry { Path = "dem.tif", Hash = "new" });
        var result = await Runner().SubmitAsync(SubmitOf("export", "dem.tif"));

        result.Deduplicated.ShouldBeFalse();
        result.TaskId.ShouldBe("task-2");
    }

    [Test]
    public void TheRequestHash_NamesThePathAndTheContent()
    {
        var prms = JsonSerializer.SerializeToElement(new { interval = 1 });
        var hash = HeavyTaskRequestHash.Compute("raster-contours", "1", "a.tif", "c1", prms);

        HeavyTaskRequestHash.Compute("raster-contours", "1", "b.tif", "c1", prms).ShouldNotBe(hash);
        HeavyTaskRequestHash.Compute("raster-contours", "1", "a.tif", "c2", prms).ShouldNotBe(hash);
        HeavyTaskRequestHash.Compute("raster-contours", "1", null, "c1", prms).ShouldNotBe(hash);
        HeavyTaskRequestHash.Compute("raster-contours", "1", "a.tif", "c1",
            JsonSerializer.SerializeToElement(new { interval = 1 })).ShouldBe(hash);
    }

    [Test]
    public void TheRequestHash_NamesTheRequesterOnlyOfATaskThatRunsOnTheirOwnToken()
    {
        var prms = JsonSerializer.SerializeToElement(new { nodeId = "Lightning" });
        var anyone = HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms);

        HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms, requesterId: null).ShouldBe(anyone);
        var alice = HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms, "alice");
        alice.ShouldNotBe(anyone);
        HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms, "bob").ShouldNotBe(alice);
        HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms, "alice").ShouldBe(alice);
        // A requester that reads as part of the rest of the input does not make another hash collide
        HeavyTaskRequestHash.Compute("photogrammetry", "2", null, null, prms, "al|ice").ShouldNotBe(alice);
    }

    [Test]
    public async Task WithDeduplicationOff_NoTaskIsReused()
    {
        _settings.DedupEnabled = false;
        Duplicate("writer", "running");

        var result = await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        result.Deduplicated.ShouldBeFalse();
        _enqueued.Count.ShouldBe(1);
    }

    // ---- An output that an unfinished task writes ----

    [Test]
    public async Task OutputThatAnActiveTaskWrites_Is409_WhateverTheToolAndTheLetterCase()
    {
        ActiveTask("running", "other", "OUT/A.tif");

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif")));

        ex.StatusCode.ShouldBe(409);
        ex.Message.ShouldBe("Another task of this dataset that has not finished writes 'out/a.tif': " +
                            "wait for it to end, or choose another output path.");
        ex.ShouldNotBeOfType<NameClashException>();
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task OtherOutputsOfActiveTasks_DoNotRefuse()
    {
        ActiveTask("running", "other", "out/b.tif");

        var result = await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        result.Deduplicated.ShouldBeFalse();
        _enqueued.Count.ShouldBe(1);
    }

    [Test]
    public async Task ARetry_IsNotRefusedByItsOwnRecord_AndRunsItsOwnRequeue()
    {
        ActiveTask("failed-task", "writer", "out/a.tif");
        Duplicate("writer", "failed-task");
        HeavyTaskAdmission? admitted = null;

        var result = await Runner().CheckSubmitAsync(Submit("writer", "in.tif", "out/a.tif"),
            (admission, _) =>
            {
                admitted = admission;
                return Task.FromResult("failed-task");
            }, ownJobId: "failed-task");

        result.TaskId.ShouldBe("failed-task");
        result.Deduplicated.ShouldBeFalse();
        admitted.ShouldNotBeNull();
        admitted.OutputPaths.ShouldBe(["out/a.tif"]);
        admitted.Label.ShouldBe("→ out/a.tif");
        _enqueued.ShouldBeEmpty();
    }

    // ---- Mask Borders is checked like any tool (FR-PRC-12, D-013) ----

    private static HeavyTaskSubmitRequest SubmitMask(string path) =>
        new(Org, Ds, "mask-borders", null, null, JsonSerializer.SerializeToElement(new { path }), false, "user", null);

    private void MaskToolOver(string path)
    {
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.GetEntry(path)).Returns(new Registry.Ports.DroneDB.Entry { Path = path, Type = EntryType.GeoRaster, Size = 10 });
        _dataset = ddb.Object;
        _tools["mask-borders"] = new MaskBordersTool(TestPaths.Policy, TestJobs.FileIndexer(), new Registry.Adapters.FileSystem());
    }

    [Test]
    public async Task ASecondMaskBordersOnTheSameOutput_WhileTheFirstRuns_Is409()
    {
        MaskToolOver("ortho/black.tif");
        ActiveTask("running", "mask-borders", "ortho/black_masked.tif");

        var ex = await Should.ThrowAsync<ConflictException>(() => Runner().SubmitAsync(SubmitMask("ortho/black.tif")));

        ex.StatusCode.ShouldBe(409);
        ex.Message.ShouldBe("Another task of this dataset that has not finished writes 'ortho/black_masked.tif': " +
                            "wait for it to end, or choose another output path.");
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task MaskBordersForAnOwnerWithNothingLeft_Is507_AndQueuesNothing()
    {
        MaskToolOver("ortho/black.tif");
        _ownerStorage.Setup(q => q.RemainingBytesAsync("owner-1", It.IsAny<CancellationToken>())).ReturnsAsync(0L);

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => Runner().SubmitAsync(SubmitMask("ortho/black.tif")));

        ex.StatusCode.ShouldBe(507);
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task MaskBorders_IsQueuedWithItsOutputAndItsLabel()
    {
        MaskToolOver("ortho/black.tif");

        await Runner().SubmitAsync(SubmitMask("ortho/black.tif"));

        var payload = _enqueued.ShouldHaveSingleItem();
        payload.ToolId.ShouldBe("mask-borders");
        payload.OutputPathsJson.ShouldBe("[\"ortho/black_masked.tif\"]");
        payload.TargetLabel.ShouldBe("→ ortho/black_masked.tif");
    }

    // ---- Set Coordinate System: its files are its outputs, and it adds none ----

    private static HeavyTaskSubmitRequest SubmitCrs(string crs, params string[] paths) =>
        new(Org, Ds, "set-raster-crs", null, null, JsonSerializer.SerializeToElement(new { paths, crs }), false, "user", null);

    private void CrsToolOver(params string[] files)
    {
        var ddb = new Mock<IDDB>();
        foreach (var file in files)
            ddb.Setup(d => d.GetEntry(file)).Returns(new Registry.Ports.DroneDB.Entry { Path = file, Type = EntryType.Image, Size = 10 });
        _dataset = ddb.Object;
        _tools["set-raster-crs"] = new SetRasterCrsTool(TestPaths.Policy, TestJobs.FileIndexer());
    }

    [Test]
    public async Task ASecondCoordinateSystemForAFileAnUnfinishedTaskWrites_Is409()
    {
        CrsToolOver("ortho/a.tif", "ortho/b.tif");
        ActiveTask("running", "set-raster-crs", "ortho/A.tif");

        var ex = await Should.ThrowAsync<ConflictException>(() =>
            Runner().SubmitAsync(SubmitCrs("EPSG:2113", "ortho/a.tif", "ortho/b.tif")));

        ex.StatusCode.ShouldBe(409);
        ex.Message.ShouldBe("Another task of this dataset that has not finished writes 'ortho/a.tif': " +
                            "wait for it to end, or choose another output path.");
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task ACoordinateSystemForAnOwnerWithNoStorageLeft_IsQueued_WithItsFilesAndItsLabel()
    {
        CrsToolOver("ortho/a.tif", "ortho/b.tif");
        OwnerHas(0);

        await Runner().SubmitAsync(SubmitCrs("EPSG:2113", "ortho/a.tif", "ortho/b.tif"));

        var payload = _enqueued.ShouldHaveSingleItem();
        payload.ToolId.ShouldBe("set-raster-crs");
        payload.OutputPathsJson.ShouldBe("[\"ortho/a.tif\",\"ortho/b.tif\"]");
        payload.TargetLabel.ShouldBe("2 files");
    }

    // ---- Quota ----

    [Test]
    public async Task Quota_IsCheckedAfterTheOutputs_AndRefusesWith429()
    {
        _settings.MaxConcurrentTasksGlobal = 1;
        _index.Setup(q => q.CountActiveUserTasksAsync(null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var ex = await Should.ThrowAsync<HeavyTaskQuotaException>(() =>
            Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif")));

        ex.StatusCode.ShouldBe(429);
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task ActiveOutput_IsRefusedBeforeTheQuota()
    {
        ActiveTask("running", "other", "out/a.tif");
        var quotaIndex = new Mock<IJobIndexQuery>(MockBehavior.Strict);

        await Should.ThrowAsync<ConflictException>(() =>
            Runner(quotaIndex: quotaIndex.Object).SubmitAsync(Submit("writer", "in.tif", "out/a.tif")));

        quotaIndex.VerifyNoOtherCalls();
    }

    // ---- The storage quota of the owner of the organization (FR-XC-26, D-039) ----

    private void OwnerHas(long? remaining) =>
        _ownerStorage.Setup(q => q.RemainingBytesAsync("owner-1", It.IsAny<CancellationToken>())).ReturnsAsync(remaining);

    private static HeavyTaskSubmitRequest SubmitWriter() => Submit("writer", "in.tif", "out/a.tif");

    [TestCase(0L, "Storage quota exceeded: the owner of this organization has 0 B left.")]
    [TestCase(9L, "Storage quota exceeded: the owner of this organization has 9 B left.")]
    public async Task Storage_OwnerWithLessThanTheEstimateLeft_Is507WithTheOneText(long remaining, string text)
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, estimate: 10);
        OwnerHas(remaining);

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => Runner().SubmitAsync(SubmitWriter()));

        ex.StatusCode.ShouldBe(507);
        ex.Message.ShouldBe(text);
        _enqueued.ShouldBeEmpty();
    }

    // FR-XC-26: the files a task replaces (overwrite) are counted in the owner's use already: only the growth of the
    // estimate counts, never below 0, as for a copy
    [TestCase(10L, 4L, 6L, true)]
    [TestCase(10L, 4L, 5L, false)]
    [TestCase(10L, 50L, 1L, true)]
    public async Task Storage_AReplace_IsCheckedForTheGrowthOfItsEstimateOnly(long estimate, long replaced, long remaining,
        bool accepted)
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, estimate: estimate, replaced: replaced);
        OwnerHas(remaining);

        if (accepted)
        {
            await Runner().SubmitAsync(SubmitWriter());
            _enqueued.Count.ShouldBe(1);
        }
        else
        {
            var ex = await Should.ThrowAsync<QuotaExceededException>(() => Runner().SubmitAsync(SubmitWriter()));
            ex.Message.ShouldBe("Storage quota exceeded: the owner of this organization has 5 B left.");
            _enqueued.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Storage_OwnerWithNothingLeft_Is507_EvenForAToolWithoutAnEstimate()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, estimate: null);
        OwnerHas(0);

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => Runner().SubmitAsync(SubmitWriter()));

        ex.StatusCode.ShouldBe(507);
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task Storage_ToolWithoutAnEstimate_PassesWhileTheOwnerHasRoomLeft()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, estimate: null);
        OwnerHas(1);

        await Runner().SubmitAsync(SubmitWriter());

        _enqueued.Count.ShouldBe(1);
    }

    [TestCase(10L)]
    [TestCase(500L)]
    [TestCase(null)]
    public async Task Storage_EstimateThatFitsOrNoLimit_Passes(long? remaining)
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, estimate: 10);
        OwnerHas(remaining);

        await Runner().SubmitAsync(SubmitWriter());

        _enqueued.Count.ShouldBe(1);
    }

    [Test]
    public async Task Storage_IsTheQuotaOfTheOwnerOfTheTargetOrganization_WhateverTheSubmitter()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true);
        OwnerHas(0);

        // A member who is not the owner submits: the owner's quota still applies (and no current user is read)
        await Should.ThrowAsync<QuotaExceededException>(() =>
            Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif", user: "member-2")));

        _ownerStorage.Verify(q => q.OwnerIdOfAsync(Org, It.IsAny<CancellationToken>()), Times.Once);
        _ownerStorage.Verify(q => q.RemainingBytesAsync("owner-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Storage_ToolThatAddsNoDatasetFiles_IsNotChecked()
    {
        var storage = new Mock<IStorageQuota>(MockBehavior.Strict);
        _ownerStorage = storage;

        await Runner().SubmitAsync(SubmitWriter());

        _enqueued.Count.ShouldBe(1);
        storage.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Storage_AToolThatWritesIntoAnotherOrganization_ChecksThatOrganization()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true, storageOrganization: "other-org");
        _ownerStorage.Setup(q => q.OwnerIdOfAsync("other-org", It.IsAny<CancellationToken>())).ReturnsAsync("owner-2");
        _ownerStorage.Setup(q => q.RemainingBytesAsync("owner-2", It.IsAny<CancellationToken>())).ReturnsAsync(0L);

        await Should.ThrowAsync<QuotaExceededException>(() => Runner().SubmitAsync(SubmitWriter()));
    }

    [Test]
    public async Task Storage_IsCheckedAfterTheDedup_ASecondClickGetsTheRunningTask()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true);
        OwnerHas(0);
        Duplicate("writer", "first-task");

        var result = await Runner().SubmitAsync(SubmitWriter());

        result.Deduplicated.ShouldBeTrue();
        result.TaskId.ShouldBe("first-task");
    }

    // ---- The submit lock ----

    [Test]
    public async Task BusySubmitLock_Is503WithRetryAfter_AndEnqueuesNothing()
    {
        var connection = new Mock<IStorageConnection>();
        connection.Setup(c => c.AcquireDistributedLock(It.IsAny<string>(), It.IsAny<TimeSpan>()))
            .Throws(new DistributedLockTimeoutException("heavy-submit"));
        var storage = new Mock<JobStorage>();
        storage.Setup(s => s.GetConnection()).Returns(connection.Object);

        var ex = await Should.ThrowAsync<TransientException>(() =>
            Runner(new HeavyTaskSubmitLock(storage.Object)).SubmitAsync(Submit("writer", "in.tif", "out/a.tif")));

        ex.Message.ShouldBe(HeavyTaskSubmitLock.BusyMessage);
        var outcome = ApiExceptionClassifier.Classify(ex, authenticated: true);
        outcome.StatusCode.ShouldBe(503);
        outcome.RetryAfterSeconds.ShouldBe(HeavyTaskSubmitLock.RetryAfterSeconds);
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public void SubmitLock_IsPerDataset_AndHasItsOwnKey()
    {
        var key = DatasetBuildCoordinator.ResourceKey(Org, Ds, DatasetBuildCoordinator.HeavySubmitKeyPrefix);

        key.ShouldStartWith("heavy-submit:");
        key.Length.ShouldBeLessThanOrEqualTo(64);
        key.ShouldNotBe(DatasetBuildCoordinator.ResourceKey(Org, Ds));
        key.ShouldNotBe(DatasetBuildCoordinator.ResourceKey(Org, "other", DatasetBuildCoordinator.HeavySubmitKeyPrefix));
    }

    [Test]
    public async Task SubmitLock_IsHeldFromTheDedupToTheEnqueue()
    {
        var submitLock = new Mock<HeavyTaskSubmitLock>(_storage, null!) { CallBase = true };
        var held = false;
        var lease = new Mock<IDisposable>();
        lease.Setup(l => l.Dispose()).Callback(() => held = false);
        submitLock.Setup(l => l.Acquire(Org, Ds)).Returns(() =>
        {
            held = true;
            return lease.Object;
        });
        var heldDuringEnqueue = false;

        await Runner(submitLock.Object).CheckSubmitAsync(Submit("writer", "in.tif", "out/a.tif"), (_, _) =>
        {
            heldDuringEnqueue = held;
            return Task.FromResult("t");
        });

        heldDuringEnqueue.ShouldBeTrue();
        held.ShouldBeFalse("released after the enqueue");
    }

    // ---- The task record ----

    [Test]
    public async Task Enqueue_StoresTheOutputPathsAndTheLabel()
    {
        await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        var payload = _enqueued.ShouldHaveSingleItem();
        payload.OutputPathsJson.ShouldBe("[\"out/a.tif\"]");
        payload.TargetLabel.ShouldBe("→ out/a.tif");
        payload.ToolId.ShouldBe("writer");
    }

    [Test]
    public async Task Enqueue_OfAToolWithoutOutputs_StoresNone()
    {
        await Runner().SubmitAsync(Submit("writer", null, null));

        var payload = _enqueued.ShouldHaveSingleItem();
        payload.OutputPathsJson.ShouldBeNull();
        payload.TargetLabel.ShouldBeNull();
    }

    [Test]
    public async Task Enqueue_CutsALabelLongerThanTheColumn()
    {
        var output = new string('a', 400) + ".tif";

        await Runner().SubmitAsync(Submit("writer", null, output));

        var label = _enqueued.ShouldHaveSingleItem().TargetLabel!;
        label.Length.ShouldBe(HeavyTaskJobs.TargetLabelMaxLength);
        label.ShouldEndWith("…");
    }

    // ---- The retry of a failed task (D-037): the submit checks run first, through CheckSubmitAsync ----

    private const string FailedJob = "failed-merge";

    // The write record of the failed task (TaskWriteRecordStore): a compare-and-swap on one stored record
    private TaskWriteRecord? _record;
    private Mock<ITaskWriteRecordStore> _records = null!;

    private (TaskRetry Retry, Mock<IJobIndexWriter> Writer) RetryOf(string state, string tool = "writer",
        string? published = null, TaskWriteRecord? record = null, object? storedParams = null)
    {
        var job = new JobIndex
        {
            JobId = FailedJob, OrgSlug = Org, DsSlug = Ds, ToolId = tool, ToolVersion = "1", CurrentState = state,
            UserId = "owner"
        };
        _index.Setup(q => q.GetByJobIdAsync(Org, Ds, FailedJob, It.IsAny<CancellationToken>())).ReturnsAsync(job);

        var request = new HeavyToolRequest(tool, "1", Org, Ds, null,
            JsonSerializer.SerializeToElement(storedParams ?? new { input = "in.tif", output = "out/a.tif" }));
        _processor.Setup(p => p.GetStoredJob(FailedJob)).Returns(new StoredJob(typeof(HeavyTaskJobWrapper),
            nameof(HeavyTaskJobWrapper.Run), [tool, "1", JsonSerializer.Serialize(request), null, CancellationToken.None]));
        _processor.Setup(p => p.GetJobParameter(FailedJob, PublishedOutputMarker.Key)).Returns(published);
        // The live state of the job: Failed until a re-queue is accepted, then queued
        var live = state == "Failed" ? JobStatus.Failed : JobStatus.Unknown;
        _processor.Setup(p => p.GetJobStatus(FailedJob)).Returns(() => live);
        _processor.Setup(p => p.Requeue(FailedJob)).Returns(() =>
        {
            if (live != JobStatus.Failed)
                return false;
            live = JobStatus.Enqueued;
            return true;
        });

        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid(), Organization = new Organization { Slug = Org } };
        var access = new Mock<IDatasetAccessResolver>();
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<AccessType>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, Mock.Of<IDDB>));
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<PermissionAction>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, Mock.Of<IDDB>));
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.IsOwnerOrAdmin(It.IsAny<Dataset>())).ReturnsAsync(true);
        var writer = new Mock<IJobIndexWriter>();

        // Without a record: a tool that adds no dataset files, which the retry has none to reset
        _record = record;
        _records = new Mock<ITaskWriteRecordStore>();
        _records.Setup(r => r.ReadAsync(FailedJob, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _record is null ? null : TaskWriteRecord.Parse(_record.ToJson()));
        _records.Setup(r => r.ChangeAsync(FailedJob, It.IsAny<Func<TaskWriteRecord?, TaskWriteRecord?>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Func<TaskWriteRecord?, TaskWriteRecord?> change, CancellationToken _) =>
            {
                var changed = change(_record is null ? null : TaskWriteRecord.Parse(_record.ToJson()));
                if (changed is null)
                    return new TaskWriteRecordChange(_record, false, true);
                _record = changed;
                return new TaskWriteRecordChange(changed, true, true);
            });

        return (new TaskRetry(new TaskAuthorizer(access.Object, _index.Object, auth.Object), _processor.Object,
            writer.Object, _records.Object,
            NullLogger<TaskRetry>.Instance, Runner()), writer);
    }

    // The record of a photogrammetry run that created its dataset and failed: rolled back, its dataset deleted later
    private static readonly TaskCreatedDataset RunDataset =
        new("org", Guid.Parse("4a7e0c1e-58f4-4d8b-9a55-2d3c1f0b9e01"), "run-2");

    private static TaskWriteRecord RolledBackRun() => new()
    {
        State = TaskWriteState.RolledBack, CreatedDataset = RunDataset, CreatedDatasetDeleteJob = "delete-run-2"
    };

    [Test]
    public async Task Retry_OfAFailedTask_RunsTheChecksThenRequeuesItsOwnJob()
    {
        var (retry, writer) = RetryOf("Failed");

        (await retry.RetryAsync(Org, Ds, FailedJob)).ShouldBeTrue();

        ((PathTool)_tools["writer"]).Validations.ShouldBe(1);
        _processor.Verify(p => p.Requeue(FailedJob), Times.Once);
        writer.Verify(w => w.ResetForRequeueAsync(FailedJob, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _enqueued.ShouldBeEmpty();
    }

    // A new request names only the parameters of its tool; the retry of a task runs the parameters it was stored with,
    // which an earlier version accepted
    [Test]
    public async Task AParameterTheSchemaDoesNotDeclare_IsRefusedAtTheSubmit_NotAtTheRetryOfAStoredTask()
    {
        _tools["writer"] = new PathTool("writer", inputSchema: """
            {"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"}},"additionalProperties":false}
            """);
        var stored = new { input = "in.tif", output = "out/a.tif", threads = 64 };

        var ex = await Should.ThrowAsync<InvalidFieldException>(() => Runner().SubmitAsync(
            new HeavyTaskSubmitRequest(Org, Ds, "writer", null, null, JsonSerializer.SerializeToElement(stored), false,
                "user", null)));

        ex.StatusCode.ShouldBe(400);
        ex.FieldErrors!.Keys.ShouldBe(["threads"]);
        ((PathTool)_tools["writer"]).Validations.ShouldBe(0);
        _enqueued.ShouldBeEmpty();

        var (retry, _) = RetryOf("Failed", storedParams: stored);

        (await retry.RetryAsync(Org, Ds, FailedJob)).ShouldBeTrue();
        _processor.Verify(p => p.Requeue(FailedJob), Times.Once);
    }

    [Test]
    public async Task Retry_OfAFailedMergeWhoseOutputAnotherActiveTaskWrites_Is409_AndRequeuesNothing()
    {
        var (retry, writer) = RetryOf("Failed");
        ActiveTask("other-task", "other", "out/a.tif");

        var ex = await Should.ThrowAsync<ConflictException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        ex.StatusCode.ShouldBe(409);
        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
        writer.Verify(w => w.ResetForRequeueAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Retry_ForAnOwnerOverAQuota_IsRefusedByTheQuota_AndRequeuesNothing()
    {
        _settings.MaxConcurrentTasksGlobal = 1;
        _index.Setup(q => q.CountActiveUserTasksAsync(null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var (retry, _) = RetryOf("Failed");

        await Should.ThrowAsync<HeavyTaskQuotaException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
    }

    // FR-XC-26: the retry of a failed task runs the storage check of the submit (the owner may have filled up since)
    [Test]
    public async Task Retry_ForAnOwnerOverTheStorageQuota_Is507_AndRequeuesNothing()
    {
        _tools["writer"] = new PathTool("writer", addsDatasetFiles: true);
        OwnerHas(0);
        var (retry, writer) = RetryOf("Failed");

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        ex.StatusCode.ShouldBe(507);
        ex.Message.ShouldBe("Storage quota exceeded: the owner of this organization has 0 B left.");
        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
        writer.Verify(w => w.ResetForRequeueAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestCase("Succeeded")]
    [TestCase("Deleted")]
    public async Task Retry_OfASucceededOrCancelledTask_Is409(string state)
    {
        var (retry, _) = RetryOf(state);

        var ex = await Should.ThrowAsync<ConflictException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        ex.StatusCode.ShouldBe(409);
        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Retry_OfATaskThatWroteItsOutput_ValidatesWithThatOutputPublished()
    {
        string? seen = null;
        _tools["writer"] = new PathTool("writer", seen: ctx => seen = ctx.PublishedOutput);
        var (retry, _) = RetryOf("Failed", published: "out/a.tif");

        await retry.RetryAsync(Org, Ds, FailedJob);

        seen.ShouldBe("out/a.tif");
    }

    [Test]
    public async Task ASubmit_ValidatesWithNoPublishedOutput()
    {
        string? seen = "unset";
        _tools["writer"] = new PathTool("writer", seen: ctx => seen = ctx.PublishedOutput);

        await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif"));

        seen.ShouldBeNull();
        _processor.Verify(p => p.GetJobParameter(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    // ---- The retry of a run that created its dataset (D-037, FR-XC-27) ----

    [Test]
    public async Task Retry_OfARunThatCreatedItsDataset_ValidatesWithThatDatasetAsItsOwn()
    {
        TaskCreatedDataset? seen = null;
        _tools["writer"] = new PathTool("writer", seen: ctx => seen = ctx.OwnCreatedDataset);
        var (retry, _) = RetryOf("Failed", record: RolledBackRun());

        (await retry.RetryAsync(Org, Ds, FailedJob)).ShouldBeTrue();

        seen.ShouldBe(new TaskCreatedDataset("org", Guid.Parse("4a7e0c1e-58f4-4d8b-9a55-2d3c1f0b9e01"), "run-2"));
    }

    [Test]
    public async Task ASubmit_ValidatesWithNoOwnCreatedDataset_EvenWhenTheServerCreatedOneForIt()
    {
        TaskCreatedDataset? seen = RunDataset;
        _tools["writer"] = new PathTool("writer", seen: ctx => seen = ctx.OwnCreatedDataset);

        await Runner().SubmitAsync(Submit("writer", "in.tif", "out/a.tif") with { CreatedDataset = RunDataset });

        seen.ShouldBeNull();
    }

    [Test]
    public async Task Retry_OfARunThatCreatedItsDataset_CancelsTheWaitingDeleteOfThatDataset_AndKeepsItInTheRecord()
    {
        _processor.Setup(p => p.Delete("delete-run-2", "Scheduled")).Returns(true);
        var (retry, _) = RetryOf("Failed", record: RolledBackRun());

        (await retry.RetryAsync(Org, Ds, FailedJob)).ShouldBeTrue();

        _processor.Verify(p => p.Delete("delete-run-2", "Scheduled"), Times.Once);
        _processor.Verify(p => p.Delete("delete-run-2"), Times.Never);
        _record.ShouldNotBeNull().ToJson().ShouldBe(
            """{"state":"open","attempt":0,"createdDataset":{"org":"org","internalRef":"4a7e0c1e-58f4-4d8b-9a55-2d3c1f0b9e01","slug":"run-2"},"datasets":[]}""");
    }

    [Test]
    public async Task Retry_RefusedByTheValidation_LeavesTheStateAndTheWriteRecordUntouched()
    {
        _tools["writer"] = new PathTool("writer", () => new ConflictException("A dataset named \"run-2\" already exists"));
        var (retry, writer) = RetryOf("Failed", record: RolledBackRun());
        var before = _record!.ToJson();

        var ex = await Should.ThrowAsync<ConflictException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        ex.Message.ShouldBe("A dataset named \"run-2\" already exists");
        _record!.ToJson().ShouldBe(before);
        _records.Verify(r => r.ChangeAsync(It.IsAny<string>(), It.IsAny<Func<TaskWriteRecord?, TaskWriteRecord?>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
        _processor.Verify(p => p.Delete(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        writer.Verify(w => w.ResetForRequeueAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task ASecondRetry_OfATaskTheFirstStartedAgain_Is409_AndKeepsTheWriteRecordOfTheNewRun()
    {
        var (retry, writer) = RetryOf("Failed", record: RolledBackRun());
        (await retry.RetryAsync(Org, Ds, FailedJob)).ShouldBeTrue();

        // The new run starts and records what it writes
        _record!.Add(new DatasetKey("org", RunDataset.InternalRef), ["odm_orthophoto/odm_orthophoto.tif"], ["odm_orthophoto"]);
        var ofTheNewRun = _record.ToJson();

        // The second click: its row still read Failed when it was authorized
        var ex = await Should.ThrowAsync<ConflictException>(() => retry.RetryAsync(Org, Ds, FailedJob));

        ex.StatusCode.ShouldBe(409);
        ex.Message.ShouldBe("The task is already running again; only a failed task can be run again");
        _record!.ToJson().ShouldBe(ofTheNewRun);
        // Only the first retry reset the record: the second never touched it, not even for a moment
        _records.Verify(r => r.ChangeAsync(FailedJob, It.IsAny<Func<TaskWriteRecord?, TaskWriteRecord?>>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _processor.Verify(p => p.Requeue(FailedJob), Times.Once);
        writer.Verify(w => w.ResetForRequeueAsync(FailedJob, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Retry_TakesTheRequeueTimeBeforeTheRequeue()
    {
        var (retry, writer) = RetryOf("Failed");
        DateTime? requeuedAt = null;
        DateTime? requeueCalled = null;
        _processor.Setup(p => p.Requeue(FailedJob)).Returns(() =>
        {
            requeueCalled = DateTime.UtcNow;
            return true;
        });
        writer.Setup(w => w.ResetForRequeueAsync(FailedJob, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string, DateTime, CancellationToken>((_, at, _) => requeuedAt = at)
            .Returns(Task.CompletedTask);

        await retry.RetryAsync(Org, Ds, FailedJob);

        requeuedAt.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(requeueCalled!.Value);
    }
}
