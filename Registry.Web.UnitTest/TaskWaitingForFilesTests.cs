using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using Registry.Web.Models;

namespace Registry.Web.Test;

/// <summary>
/// A build that finds files missing (an .obj without its .mtl) returns as libddb defers it, so its job succeeds: the
/// task lists say that the task waits for files, and which ones, while its entry waits for them. It is read from
/// libddb's pending markers when the list is made, with the rule of the build e-mails (the real
/// <see cref="Services.BuildNotifications.BuildOutcomeClassifier"/> here, over a mocked manifest), for the succeeded builds only and with one native
/// call per dataset.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskWaitingForFilesTests"
/// </summary>
[TestFixture]
public class TaskWaitingForFilesTests
{
    private const string Folder = "/data/datasets/org/ds";
    private const string Model = "house.obj";
    private const string ModelHash = "model-hash";
    private const string Mtl = "odm_textured_model_geo.mtl";

    private RegistryContext _db = null!;
    private Mock<IDDB> _ddb = null!;
    private Mock<IBuildArtifactResolver> _builds = null!;
    private readonly Dictionary<string, EntryBuildArtifacts> _entries = [];
    private int _opened;

    [SetUp]
    public void SetUp()
    {
        _db = TestDb.CreateContext<RegistryContext>();
        _ddb = new Mock<IDDB>();
        _ddb.SetupGet(d => d.DatasetFolderPath).Returns(Folder);
        _ddb.Setup(d => d.GetPendingBuildInfo()).Returns([]);
        _builds = new Mock<IBuildArtifactResolver>();
        _builds.Setup(b => b.GetBuilds(It.IsAny<IDDB>(), It.IsAny<IReadOnlyList<string>>()))
            .Returns<IDDB, IReadOnlyList<string>>((_, paths) =>
                [.. paths.Select(p => _entries.TryGetValue(p, out var e) ? e : new EntryBuildArtifacts { Path = p })]);
        _entries.Clear();
        _opened = 0;
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private void AddTask(string id, string? path, string state = "Succeeded", string toolId = "build",
        string? hash = ModelHash, string ds = "ds", int minutesAgo = 0)
    {
        _db.JobIndices.Add(new JobIndex
        {
            JobId = id, OrgSlug = "org", DsSlug = ds, Path = path, Hash = hash, ToolId = toolId, ToolVersion = "1",
            CurrentState = state, CreatedAtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo)
        });
        _db.SaveChanges();
    }

    // The model's build found its .mtl missing: libddb keeps the marker of this content, waiting for it
    private void ModelWaitsForItsMtl()
    {
        _entries[Model] = TestBuilds.Pending(Folder, Model, EntryType.Model, ModelHash, Mtl);
        _ddb.Setup(d => d.GetPendingBuildInfo()).Returns(
        [
            new PendingBuildInfo { Path = Model, Hash = ModelHash, MissingDependencies = [Mtl], AwaitingFiles = true }
        ]);
    }

    private BuildTaskWaits Waits(IDdbManager? ddbManager = null) =>
        TestJobs.BuildTaskWaits(_db, _builds.Object, ddbManager);

    // The canonical page is the one every reader of the dataset shares: cached, and computed by the history of the
    // cache's own scope, which opens the index by the dataset's key; a filtered page is read with the request's dataset
    private TaskHistory History(bool canonical = false)
    {
        Func<IDDB> open = () =>
        {
            _opened++;
            return _ddb.Object;
        };
        var access = new Mock<IDatasetAccessResolver>();
        access.Setup(a => a.ResolveAsync("org", "ds", PermissionMatrix.DatasetRead, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(
                new Dataset { Slug = "ds", Organization = new Organization { Slug = "org" } }, open));
        var indexes = new Mock<IDdbManager>();
        indexes.Setup(m => m.Open("org", It.IsAny<Guid>())).Returns(open);
        var auth = new Mock<IAuthManager>();
        var scopes = new TestScopes();
        return scopes.Add(new TaskHistory(new JobIndexQuery(_db),
            canonical ? TestCaches.Records(scopes: scopes) : Mock.Of<IRecordCache>(),
            new TaskAuthorizer(access.Object, new JobIndexQuery(_db), auth.Object), null!,
            new TaskListWaits(Waits(indexes.Object), TestJobs.BuildTurns()),
            TestSettings.Options<ProcessingPlatformSettings>(new AppSettings())));
    }

    private async Task<Models.DTO.TaskSummaryDto[]> ListAsync(bool canonical) =>
        (await History(canonical).ListPageAsync("org", "ds", canonical ? null : "build", null, 0, 50)).Items;

    [TestCase(true)]
    [TestCase(false)]
    public async Task List_ASucceededBuildWhoseEntryWaitsForFiles_WaitsForThem_AndNoOtherTask(bool canonical)
    {
        ModelWaitsForItsMtl();
        _entries["ortho.tif"] = TestBuilds.Build(Folder, "ortho.tif", EntryType.GeoRaster, "ortho-hash",
            BuildState.Complete);
        AddTask("waits", Model);
        // An earlier content of the model, built then: its task does not wait for the file of the new one
        AddTask("earlier", Model, hash: "earlier-hash", minutesAgo: 60);
        AddTask("built", "ortho.tif", hash: "ortho-hash");
        AddTask("failed", "broken.laz", state: "Failed", hash: "laz-hash");
        AddTask("running", "cloud.laz", state: "Processing", hash: "cloud-hash");

        var page = await ListAsync(canonical);

        page.Single(t => t.TaskId == "waits").ShouldSatisfyAllConditions(
            t => t.WaitingForFiles.ShouldBeTrue(),
            t => t.MissingFiles.ShouldBe([Mtl]));
        page.Where(t => t.TaskId != "waits").ShouldAllBe(t => !t.WaitingForFiles && t.MissingFiles == null);
        // Only the succeeded builds are looked up: one manifest call and one marker read for the page
        _builds.Verify(b => b.GetBuilds(_ddb.Object,
            It.Is<IReadOnlyList<string>>(p => p.Count == 2 && p.Contains(Model) && p.Contains("ortho.tif"))), Times.Once);
        _ddb.Verify(d => d.GetPendingBuildInfo(), Times.Once);
    }

    /// <summary>
    /// Every attempt to build the model before its .mtl arrives ends succeeded without building, and each of them
    /// matches the wait of the entry. The end of an attempt (and the completeness sweep, for earlier ones) leaves the
    /// newest in the job index, so the list shows one task that waits.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task List_AfterTheEarlierAttemptsAreRemoved_OneTaskWaitsForTheModel(bool canonical)
    {
        ModelWaitsForItsMtl();
        AddTask("first", Model, minutesAgo: 120);
        AddTask("retried", Model, minutesAgo: 60);
        AddTask("latest", Model);
        AddTask("task-without-hash", Model, hash: null, minutesAgo: 30);
        (await ListAsync(canonical)).Count(t => t.WaitingForFiles).ShouldBe(4);
        _db.ChangeTracker.Clear();

        var removed = await new JobIndexWriter(_db, NullLogger<JobIndexWriter>.Instance, Mock.Of<IRecordCache>())
            .DeleteEarlierSucceededBuildsAsync("org", "ds", Model, ModelHash);

        removed.ShouldBe(3);
        var page = await ListAsync(canonical);
        page.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            t => t.TaskId.ShouldBe("latest"),
            t => t.WaitingForFiles.ShouldBeTrue(),
            t => t.MissingFiles.ShouldBe([Mtl]));
    }

    // FR-PRC-23 (D-020): the same .obj in two folders has two markers; each task waits for the .mtl of its own folder
    [TestCase(true)]
    [TestCase(false)]
    public async Task List_TwoIdenticalModelsInTwoFolders_EachWaitsForItsOwnMtl(bool canonical)
    {
        _entries["mixA/model.obj"] = TestBuilds.Pending(Folder, "mixA/model.obj", EntryType.Model, ModelHash, "mixA/brighton.mtl");
        _entries["mixB/model.obj"] = TestBuilds.Pending(Folder, "mixB/model.obj", EntryType.Model, ModelHash, "mixB/brighton.mtl");
        _ddb.Setup(d => d.GetPendingBuildInfo()).Returns(
        [
            new PendingBuildInfo { Path = "mixA/model.obj", Hash = ModelHash, Key = ModelHash, MissingDependencies = ["mixA/brighton.mtl"], AwaitingFiles = true },
            new PendingBuildInfo { Path = "mixB/model.obj", Hash = ModelHash, Key = ModelHash, MissingDependencies = ["mixB/brighton.mtl"], AwaitingFiles = true }
        ]);
        AddTask("a", "mixA/model.obj");
        AddTask("b", "mixB/model.obj", minutesAgo: 5);

        var page = await ListAsync(canonical);

        page.Single(t => t.TaskId == "a").MissingFiles.ShouldBe(["mixA/brighton.mtl"]);
        page.Single(t => t.TaskId == "b").MissingFiles.ShouldBe(["mixB/brighton.mtl"]);
        page.ShouldAllBe(t => t.WaitingForFiles);
    }

    // The marker that waits is the one of the key libddb names now: a marker of the same path and content under another
    // key (the model had another georeference when its build was deferred) is not the news of this entry
    [Test]
    public async Task List_AMarkerOfAnotherBuildKeyOfTheSamePathAndContent_IsNotTheEntrys()
    {
        var key = ModelHash + "-0123456789abcdef";
        _entries[Model] = TestBuilds.Keyed(Folder, Model, EntryType.Model, ModelHash, key, BuildState.None);
        _ddb.Setup(d => d.GetPendingBuildInfo()).Returns(
        [
            new PendingBuildInfo { Path = Model, Hash = ModelHash, Key = ModelHash + "-fedcba9876543210", MissingDependencies = [Mtl], AwaitingFiles = true }
        ]);
        AddTask("a", Model);

        (await ListAsync(canonical: false)).ShouldHaveSingleItem().WaitingForFiles.ShouldBeFalse();

        // The marker of its own key waits
        _ddb.Setup(d => d.GetPendingBuildInfo()).Returns(
        [
            new PendingBuildInfo { Path = Model, Hash = ModelHash, Key = key, MissingDependencies = [Mtl], AwaitingFiles = true }
        ]);
        _entries[Model] = TestBuilds.Keyed(Folder, Model, EntryType.Model, ModelHash, key, BuildState.Pending);
        (await ListAsync(canonical: false)).ShouldHaveSingleItem().MissingFiles.ShouldBe([Mtl]);
    }

    [Test]
    public async Task List_TheFileArrivedAndTheEntryIsBuilt_TheTaskNoLongerWaits()
    {
        _entries[Model] = TestBuilds.Build(Folder, Model, EntryType.Model, ModelHash, BuildState.Complete);
        AddTask("waited", Model);

        var page = await ListAsync(canonical: false);

        page.ShouldHaveSingleItem().WaitingForFiles.ShouldBeFalse();
        // A complete build needs no marker
        _ddb.Verify(d => d.GetPendingBuildInfo(), Times.Never);
    }

    [Test]
    public async Task List_WithoutASucceededBuild_DoesNotOpenTheIndex()
    {
        AddTask("failed", "broken.laz", state: "Failed");
        AddTask("extract", "photos.zip", toolId: "archive-extract");
        AddTask("pending", null);

        var page = await ListAsync(canonical: true);

        page.Length.ShouldBe(3);
        page.ShouldAllBe(t => !t.WaitingForFiles);
        _opened.ShouldBe(0);
        _builds.Verify(b => b.GetBuilds(It.IsAny<IDDB>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
    }

    [Test]
    public async Task List_AnIndexThatCannotBeRead_ListsTheTasksAsTheyAre()
    {
        _builds.Setup(b => b.GetBuilds(It.IsAny<IDDB>(), It.IsAny<IReadOnlyList<string>>()))
            .Throws(new DdbException("database is locked"));
        AddTask("waits", Model);

        var page = await ListAsync(canonical: false);

        page.ShouldHaveSingleItem().WaitingForFiles.ShouldBeFalse();
    }

    [Test]
    public async Task Status_OfASucceededBuildWhoseEntryWaitsForFiles_WaitsForThem()
    {
        ModelWaitsForItsMtl();
        AddTask("waits", Model);

        var status = await History().GetStatusAsync("org", "ds", "waits");

        status.WaitingForFiles.ShouldBeTrue();
        status.MissingFiles.ShouldBe([Mtl]);
    }

    [Test]
    public async Task FindAsync_TasksOfSeveralDatasets_OpensEachIndexOnce_AndSkipsADeletedDataset()
    {
        var org = Seed.Organization(_db, "org");
        var first = Seed.Dataset(_db, org, "ds");
        var second = Seed.Dataset(_db, org, "other");
        _db.SaveChanges();
        ModelWaitsForItsMtl();
        var otherDdb = new Mock<IDDB>();
        otherDdb.Setup(d => d.GetPendingBuildInfo()).Returns([]);
        var manager = new Mock<IDdbManager>();
        manager.Setup(m => m.Open("org", first.InternalRef)).Returns(_ddb.Object);
        manager.Setup(m => m.Open("org", second.InternalRef)).Returns(otherDdb.Object);
        AddTask("waits", Model);
        AddTask("waits-too", Model, minutesAgo: 5);
        AddTask("other", "ortho.tif", ds: "other");
        AddTask("deleted", Model, ds: "gone");

        var waits = await Waits(manager.Object).FindAsync([.. _db.JobIndices]);

        waits.MissingFilesOf("waits").ShouldBe([Mtl]);
        waits.MissingFilesOf("waits-too").ShouldBe([Mtl]);
        waits.MissingFilesOf("other").ShouldBeNull();
        waits.MissingFilesOf("deleted").ShouldBeNull();
        manager.Verify(m => m.Open("org", first.InternalRef), Times.Once);
        manager.Verify(m => m.Open("org", second.InternalRef), Times.Once);
        manager.Verify(m => m.Open(It.IsAny<string>(), It.IsAny<Guid>()), Times.Exactly(2));
    }
}
