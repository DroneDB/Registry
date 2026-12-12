using System;
using Registry.Adapters.Testing;
using Registry.Ports;
using Registry.Web.Services.Jobs;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Hangfire.Common;
using Hangfire.InMemory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Shouldly;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

/// <summary>
/// Status rules of <see cref="BuildStatusService"/> ("building" and "queued" while a build task is unfinished, then
/// "pending" &gt; ready &gt; "failed" &gt; "notBuilt") and their data access: one build manifest call
/// (<see cref="IDdbBuild.GetBuildArtifacts"/>) and job index queries scoped to the listed
/// paths, run against the real <see cref="JobIndexQuery"/> on an in-memory context.
/// </summary>
[TestFixture]
public class BuildStatusServiceTest : TestBase
{
    private RegistryContext _context;
    private JobIndexQuery _jobIndexQuery;
    private Mock<IDDB> _ddbMock;
    private ILogger<BuildStatusService> _logger;
    private Dictionary<string, EntryBuildArtifacts> _native;
    private List<string[]> _statusCalls;
    private int _jobSeq;

    private const string OrgSlug = "org";
    private const string DsSlug = "ds";

    [SetUp]
    public void Setup()
    {
        _context = TestDb.CreateContext<RegistryContext>();
        _jobIndexQuery = new JobIndexQuery(_context);
        _ddbMock = new Mock<IDDB>();
        _logger = CreateTestLogger<BuildStatusService>();
        _native = new Dictionary<string, EntryBuildArtifacts>();
        _statusCalls = [];
        _jobSeq = 0;

        _ddbMock.Setup(x => x.GetPendingBuildInfo()).Returns([]);
        _ddbMock.Setup(x => x.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> paths) =>
            {
                _statusCalls.Add([.. paths]);
                return paths.Select(p => _native.TryGetValue(p, out var s) ? s : TestBuilds.Missing(p)).ToArray();
            });
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    private BuildStatusService CreateService() =>
        new(_jobIndexQuery, TestPorts.Artifacts(), TestPorts.Urls(), _logger);

    private static EntryDto Entry(string path, EntryType type = EntryType.GeoRaster) =>
        new() { Path = path, Type = type };

    private const string Folder = "/datasets/ds";

    private void Native(string path, bool buildable = true, bool complete = false) =>
        _native[path] = buildable
            ? TestBuilds.Build(Folder, path, EntryType.GeoRaster, "h-" + path,
                complete ? BuildState.Complete : BuildState.None)
            : TestBuilds.NotBuildable(path);

    // libddb's pending marker: the build waits for the missing dependencies
    private void NativePending(string path, params string[] missing) =>
        _native[path] = TestBuilds.Pending(Folder, path, EntryType.Vector, "h-" + path, missing);

    // The method text the job index keeps for each job (Hangfire's own, as the enqueuer stores it)
    private static readonly string BuildJobText =
        Job.FromExpression<DdbJobs>(j => j.Build(OrgSlug, Guid.Empty, "m.obj", false, null)).ToString();
    private static readonly string RebuildJobText =
        Job.FromExpression<DdbJobs>(j => j.RebuildInBackground(OrgSlug, Guid.Empty, "m.obj", null)).ToString();

    private JobIndex AddJob(string path, string state, DateTime? createdAt = null, string toolId = "build",
        string dsSlug = DsSlug, string? methodDisplay = null)
    {
        var job = new JobIndex
        {
            JobId = "j" + ++_jobSeq, OrgSlug = OrgSlug, DsSlug = dsSlug, Path = path, ToolId = toolId,
            CurrentState = state, CreatedAtUtc = createdAt ?? DateTime.UtcNow, MethodDisplay = methodDisplay
        };
        _context.JobIndices.Add(job);
        _context.SaveChanges();
        return job;
    }

    [Test]
    public async Task AnnotateAsync_NoBuildableEntries_SkipsAllLookups()
    {
        var entries = new[] { Entry("readme.txt", EntryType.Markdown), Entry("photo.jpg", EntryType.Image) };

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, entries);

        entries.ShouldAllBe(e => e.BuildStatus == null);
        _statusCalls.ShouldBeEmpty();
        _ddbMock.Verify(x => x.GetPendingBuildInfo(), Times.Never);
    }

    [Test]
    public async Task AnnotateAsync_ActiveBuildJob_MarksBuilding()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif");
        AddJob("ortho.tif", "Processing");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("building");
        entry.BuildMissingDependencies.ShouldBeNull();
    }

    // A model of the older layout that still opens: its background rebuild may wait for days on a queue of one worker
    [TestCase("Enqueued")]
    [TestCase("Scheduled")]
    [TestCase("Created")]
    public async Task AnnotateAsync_BackgroundRebuildThatOnlyWaits_ShowsNoStatus(string state)
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", state, methodDisplay: RebuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull("the model is usable: neither building nor queued");
        entry.BuildMissingDependencies.ShouldBeNull();
    }

    [Test]
    public async Task AnnotateAsync_BackgroundRebuildThatOnlyWaits_AfterAFailedOne_ShowsNoStatus()
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", "Failed", DateTime.UtcNow.AddHours(-3), methodDisplay: RebuildJobText);
        AddJob("model.obj", "Enqueued", DateTime.UtcNow, methodDisplay: RebuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull();
    }

    [Test]
    public async Task AnnotateAsync_BackgroundRebuildThatProcesses_IsBuilding()
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", "Processing", methodDisplay: RebuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("building");
    }

    // A build task that no worker runs yet waits for its turn: "queued" is a task that exists
    [TestCase("Enqueued")]
    [TestCase("Waiting")]
    [TestCase("Scheduled")]
    [TestCase("Created")]
    [TestCase("Indexing")]
    public async Task AnnotateAsync_PlainBuildThatWaitsForItsTurn_IsQueued(string state)
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", state, methodDisplay: BuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("queued");
    }

    [Test]
    public async Task AnnotateAsync_WaitingRebuildBesideAUsersBuild_IsQueued()
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", "Enqueued", methodDisplay: RebuildJobText);
        AddJob("model.obj", "Enqueued", methodDisplay: BuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("queued", "the user's build waits for its turn");
    }

    [Test]
    public async Task AnnotateAsync_ABuildThatRunsBesideOneThatWaits_IsBuilding()
    {
        var entry = Entry("model.obj", EntryType.Model);
        Native("model.obj");
        AddJob("model.obj", "Enqueued", methodDisplay: BuildJobText);
        AddJob("model.obj", "Processing", methodDisplay: BuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("building");
    }

    [Test]
    public async Task AnnotateAsync_WaitingRebuildOfAnEntryOnHold_ShowsPendingAsWithoutAJob()
    {
        var entry = Entry("layer.shp", EntryType.Vector);
        NativePending("layer.shp", "layer.dbf");
        AddJob("layer.shp", "Enqueued", methodDisplay: RebuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("pending");
        entry.BuildMissingDependencies.ShouldBe(["layer.dbf"]);
    }

    [Test]
    public async Task AnnotateAsync_ActiveJobOfAnotherToolOrDataset_IsNotBuilding()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif", complete: true);
        AddJob("ortho.tif", "Processing", toolId: "raster-export");
        AddJob("ortho.tif", "Processing", dsSlug: "other");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull();
    }

    [Test]
    public async Task AnnotateAsync_PendingWithMissingDeps_MarksPendingAndSurfacesDeps()
    {
        var entry = Entry("layer.shp", EntryType.Vector);
        NativePending("layer.shp", "layer.dbf");
        AddJob("layer.shp", "Failed");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("pending");
        entry.BuildMissingDependencies.ShouldBe(["layer.dbf"]);
        entry.BuildAwaitingFiles.ShouldBe(true);
    }

    // Whether a pending build waits for an upload is libddb's answer, passed through as it reports it
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnnotateAsync_Pending_ReportsTheAwaitingFilesOfLibddb(bool awaitingFiles)
    {
        var entry = Entry("layer.shp", EntryType.Vector);
        NativePending("layer.shp", "layer.dbf");
        _native["layer.shp"].Build!.AwaitingFiles = awaitingFiles;

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("pending");
        entry.BuildAwaitingFiles.ShouldBe(awaitingFiles);
    }

    [Test]
    public async Task AnnotateAsync_ReleasedPendingMarker_IsPendingAndAwaitsNoFile()
    {
        // The add of a missing file released the marker: due at once, no file awaited
        var entry = Entry("layer.shp", EntryType.Vector);
        NativePending("layer.shp");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("pending");
        entry.BuildMissingDependencies.ShouldBeEmpty();
        entry.BuildAwaitingFiles.ShouldBe(false);
    }

    [Test]
    public async Task AnnotateAsync_BuildComplete_LeavesStatusNull()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif", complete: true);
        AddJob("ortho.tif", "Failed");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull();
        entry.BuildMissingDependencies.ShouldBeNull();
        entry.BuildAwaitingFiles.ShouldBeNull();
    }

    [Test]
    public async Task AnnotateAsync_LastJobFailedAndIncomplete_MarksFailed()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif", complete: false);
        AddJob("ortho.tif", "Succeeded", DateTime.UtcNow.AddHours(-1));
        AddJob("ortho.tif", "Failed", DateTime.UtcNow);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("failed");
    }

    [Test]
    public async Task AnnotateAsync_OlderFailureThenNewerSuccess_MarksNotBuilt()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif", complete: false);
        AddJob("ortho.tif", "Failed", DateTime.UtcNow.AddHours(-1));
        AddJob("ortho.tif", "Succeeded", DateTime.UtcNow);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("notBuilt");
    }

    /// <summary>
    /// A buildable entry that is not built and has no build task is never "queued": nothing would build it (libddb
    /// dropped the build of a shapefile whose .dbf was deleted, and the shapefile said "queued" for good).
    /// </summary>
    [Test]
    public async Task AnnotateAsync_NotBuiltWithoutATask_IsNotBuiltAndNotQueued()
    {
        var entry = Entry("ortho.tif");
        Native("ortho.tif", complete: false);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("notBuilt");
    }

    [Test]
    public async Task AnnotateAsync_NotBuildableEntry_LeavesStatusNull()
    {
        var entry = Entry("weird.tif");
        Native("weird.tif", buildable: false);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull();
        _ddbMock.Verify(x => x.GetPendingBuildInfo(), Times.Never);
    }

    [Test]
    public async Task AnnotateAsync_PendingMarkerOfABuildRunningOutsideAJob_MarksPending()
    {
        // libddb reports "building" (the lock wins) with the marker's missing dependencies
        var entry = Entry("layer.shp", EntryType.Vector);
        NativePending("layer.shp", "layer.dbf");
        _native["layer.shp"].Build!.State = BuildState.Building;

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBe("pending");
        entry.BuildMissingDependencies.ShouldBe(["layer.dbf"]);
    }

    // A companion file of `main` (a .dbf of a .shp): libddb's manifest names the build of its main file as its build
    private void NativeCompanion(string path, string main) =>
        _native[path] = new EntryBuildArtifacts
            { Path = path, Exists = true, Hash = "h-" + path, Type = EntryType.Generic, Build = _native[main].Build };

    // The shapefile v/site.shp, whose build libddb dropped, with its .dbf
    private EntryDto UnbuiltShapefileWithItsDbf()
    {
        _native["v/site.shp"] = TestBuilds.Build(Folder, "v/site.shp", EntryType.Vector, "h-shp", BuildState.None);
        NativeCompanion("v/site.dbf", "v/site.shp");
        return Entry("v/site.shp", EntryType.Vector);
    }

    /// <summary>
    /// The upload of a .dbf queues the build of the .dbf, and that task builds the .shp: the .shp is "queued", then
    /// "building", never "notBuilt" (red before: "notBuilt" while the task ran, and the Hub offered a second build).
    /// </summary>
    [TestCase("Enqueued", "queued")]
    [TestCase("Scheduled", "queued")]
    [TestCase("Processing", "building")]
    public async Task AnnotateAsync_ABuildTaskOfACompanionFile_IsATaskOfItsMainFile(string state, string expected)
    {
        var shp = UnbuiltShapefileWithItsDbf();
        AddJob("v/site.dbf", state, methodDisplay: BuildJobText);

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [shp]);

        shp.BuildStatus.ShouldBe(expected);
    }

    /// <summary>
    /// A companion file listed beside its main file has no status of its own: its build, its artifacts and its Build
    /// action are its main file's, which shows the task. The manifest is asked about the .dbf once, for its task.
    /// </summary>
    [Test]
    public async Task AnnotateAsync_ACompanionFileListedBesideItsMainFile_HasNoStatusOfItsOwn()
    {
        var shp = UnbuiltShapefileWithItsDbf();
        var dbf = Entry("v/site.dbf", EntryType.Generic);
        AddJob("v/site.dbf", "Processing");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [shp, dbf]);

        shp.BuildStatus.ShouldBe("building");
        dbf.BuildStatus.ShouldBeNull();
        _statusCalls.Select(c => string.Join(",", c)).ShouldBe(["v/site.shp", "v/site.dbf"]);
    }

    /// <summary>A file of the same content shares the build: the task of one builds the other.</summary>
    [Test]
    public async Task AnnotateAsync_ATaskOfAFileOfTheSameContent_IsATaskOfTheEntry()
    {
        _native["a.laz"] = TestBuilds.Build(Folder, "a.laz", EntryType.PointCloud, "same", BuildState.None);
        _native["b.laz"] = TestBuilds.Build(Folder, "b.laz", EntryType.PointCloud, "same", BuildState.Building);
        var a = Entry("a.laz", EntryType.PointCloud);
        AddJob("b.laz", "Processing");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [a]);

        a.BuildStatus.ShouldBe("building");
    }

    /// <summary>The task of another file beside the entry, with a build of its own, is not the entry's.</summary>
    [Test]
    public async Task AnnotateAsync_ATaskOfAnotherFileBeside_IsNotATaskOfTheEntry()
    {
        var shp = UnbuiltShapefileWithItsDbf();
        Native("v/ortho.tif");
        AddJob("v/ortho.tif", "Processing");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [shp]);

        shp.BuildStatus.ShouldBe("notBuilt");
    }

    /// <summary>
    /// The tasks of other folders are not read: a companion file is beside its main file, and the manifest is asked
    /// about nothing more than the listing.
    /// </summary>
    [Test]
    public async Task AnnotateAsync_TheTasksOfOtherFolders_CostNoManifestCall()
    {
        var shp = UnbuiltShapefileWithItsDbf();
        AddJob("w/site.dbf", "Processing");
        AddJob("v/sub/site.dbf", "Enqueued");
        AddJob("site.dbf", "Enqueued");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [shp]);

        shp.BuildStatus.ShouldBe("notBuilt");
        _statusCalls.Select(c => string.Join(",", c)).ShouldBe(["v/site.shp"]);
    }

    /// <summary>The last build of the companion's task failed and none is left: the main file is not built, nothing runs.</summary>
    [Test]
    public async Task AnnotateAsync_AFinishedTaskOfACompanionFile_LeavesTheMainFileWithoutATask()
    {
        var shp = UnbuiltShapefileWithItsDbf();
        AddJob("v/site.dbf", "Succeeded");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [shp]);

        shp.BuildStatus.ShouldBe("notBuilt");
        _statusCalls.Select(c => string.Join(",", c)).ShouldBe(["v/site.shp"]);
    }

    [Test]
    public async Task AnnotateAsync_NativeStatusFails_LeavesStatusesNull()
    {
        var entry = Entry("ortho.tif");
        _ddbMock.Setup(x => x.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>())).Throws(new InvalidOperationException("boom"));

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);

        entry.BuildStatus.ShouldBeNull();
    }

    [Test]
    public async Task AnnotateAsync_200Rasters_UsesOneNativeBatchCall()
    {
        var entries = Enumerable.Range(0, 200).Select(i => Entry($"ortho_{i}.tif")).ToList();
        foreach (var e in entries)
            Native(e.Path, complete: true);
        // Job history of other entries of the dataset is not read
        for (var i = 0; i < 50; i++)
            AddJob($"elsewhere_{i}.tif", "Succeeded");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, entries);

        // One manifest call answers buildability, the pending marker and completeness
        _statusCalls.Count.ShouldBe(1);
        _statusCalls[0].Length.ShouldBe(200);
        _ddbMock.Verify(x => x.GetPendingBuildInfo(), Times.Never);
        entries.ShouldAllBe(e => e.BuildStatus == null);
    }

    [Test]
    public async Task AnnotateAsync_MixedListing_EachRuleApplies()
    {
        var queued = Entry("a.tif");
        var pending = Entry("b.obj", EntryType.Model);
        var ready = Entry("c.laz", EntryType.PointCloud);
        var failed = Entry("d.tif");
        var notBuilt = Entry("e.tif");
        var image = Entry("f.jpg", EntryType.GeoImage);
        var building = Entry("g.tif");
        Native("a.tif");
        NativePending("b.obj", "b.mtl");
        Native("c.laz", complete: true);
        Native("d.tif");
        Native("e.tif");
        Native("g.tif");
        AddJob("a.tif", "Enqueued");
        AddJob("d.tif", "Failed");
        AddJob("g.tif", "Processing");

        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object,
            [queued, pending, ready, failed, notBuilt, image, building]);

        queued.BuildStatus.ShouldBe("queued");
        pending.BuildStatus.ShouldBe("pending");
        ready.BuildStatus.ShouldBeNull();
        failed.BuildStatus.ShouldBe("failed");
        notBuilt.BuildStatus.ShouldBe("notBuilt");
        image.BuildStatus.ShouldBeNull();
        building.BuildStatus.ShouldBe("building");
        _statusCalls.Single().ShouldBe(["a.tif", "b.obj", "c.laz", "d.tif", "e.tif", "g.tif"]);
    }

    [Test]
    public async Task AnnotateAsync_PendingRetryFailsForNonDependencyReason_MarksFailed()
    {
        // A pending OBJ was deferred by its original (succeeded) build job. The retry is the
        // indexed build enqueued by the pending-build job (PendingBuildEnqueuer); build the JobIndex
        // row from that exact payload so the Path BuildStatusService matches on is the real one.
        const string path = "sub/model.obj";
        var entry = Entry(path, EntryType.Model);
        // The pending-build enqueuer reads the dataset's markers; the listing reads the manifest
        NativePending(path, "sub/model.mtl");
        _ddbMock.Setup(x => x.GetPendingBuildInfo()).Returns([
            PendingMarkers.Of(path, "h1", 0, "sub/model.mtl")
        ]);

        IndexPayload? retryMeta = null;
        var jobs = new Mock<IBackgroundJobsProcessor>();
        jobs.Setup(x => x.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Action<DdbJobs>>, IndexPayload>((_, meta) => retryMeta = meta)
            .Returns("retry-1");
        AddJob(path, "Succeeded", DateTime.UtcNow.AddMinutes(-5));

        var manager = new Mock<IDdbManager>();
        var folderOrg = OrgSlug;
        var internalRef = Guid.NewGuid();
        manager.Setup(m => m.TryParseDatasetFolder(It.IsAny<string>(), out folderOrg, out internalRef)).Returns(true);
        new PendingBuildEnqueuer(TestJobs.Scheduler(jobs.Object), _jobIndexQuery, manager.Object, new InMemoryStorage(),
                new FakeTime(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000).UtcDateTime))
            .Run(_ddbMock.Object, OrgSlug, DsSlug,
                JobConsole.For(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null));

        retryMeta.ShouldNotBeNull();
        var retry = new JobIndex
        {
            JobId = "retry-1", OrgSlug = retryMeta.OrgSlug, DsSlug = retryMeta.DsSlug, Hash = retryMeta.Hash,
            Path = retryMeta.Path, ToolId = retryMeta.ToolId, CurrentState = "Processing",
            CreatedAtUtc = DateTime.UtcNow
        };
        _context.JobIndices.Add(retry);
        _context.SaveChanges();

        // While the retry runs it is "building".
        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);
        entry.BuildStatus.ShouldBe("building");

        // The attempt consumed ".pending" and failed for a non-dependency reason: "failed".
        _ddbMock.Setup(x => x.GetPendingBuildInfo()).Returns([]);
        Native(path, complete: false);
        retry.CurrentState = "Failed";
        _context.SaveChanges();
        entry.BuildStatus = null;
        await CreateService().AnnotateAsync(OrgSlug, DsSlug, _ddbMock.Object, [entry]);
        entry.BuildStatus.ShouldBe("failed");
    }
}
