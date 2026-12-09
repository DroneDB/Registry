using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: a build is queued for the path of its entry, so a file moved, renamed or transferred while its
/// build waited took no build along. The build queued for the old path failed ("... is not a valid path in the
/// database") and the file at its new path showed "queued" for good with no task. Now the move withdraws the builds of
/// the path it leaves that no worker has started, queues a build of each file that is not built at the path it comes
/// to (a file, the files of a folder, a file transferred to another dataset), and a build that started before the move
/// ends without failing when it finds its entry gone. The queued builds are run here with the build job, so each
/// moved file ends up built at its new path.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~MovedUnbuiltFilesNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
[Category(TestCategories.Network)]
public class MovedUnbuiltFilesNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private const string OtherDs = "other";
    private static readonly string GeoRasterUrl = TestData.Url("testdata/raster/byte.tif");

    private readonly NativeDdbWrapper _wrapper = new();
    private string _geoRaster = null!;
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private RegistryContext _jobsContext = null!;
    private RecordingBuildJobs _jobs = null!;
    private DdbManager _ddbManager = null!;
    private BuildArtifactResolver _artifacts = null!;
    private DDB _ddb = null!;
    private DDB _other = null!;
    private Guid _ref;
    private ObjectServices _services = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() =>
        _geoRaster = TestDownloadCache.GetOrDownload(GeoRasterUrl,
            Path.Combine(Path.GetTempPath(), nameof(MovedUnbuiltFilesNativeTests)));

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "movedunbuilt-" + Guid.NewGuid().ToString("N"));
        _ref = Guid.NewGuid();
        var otherRef = Guid.NewGuid();
        _ddb = NewDataset(_ref);
        _other = NewDataset(otherRef);

        _db = TestDb.CreateFile<RegistryContext>();
        var datasets = new Mock<IDatasetResolver>();
        await using (var context = _db.NewContext())
        {
            var org = Seed.Organization(context, Org);
            var dataset = Seed.Dataset(context, org, Ds, _ref);
            var other = Seed.Dataset(context, org, OtherDs, otherRef);
            await context.SaveChangesAsync();
            datasets.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(dataset);
            datasets.Setup(u => u.GetDatasetAsync(Org, OtherDs, It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(other);
        }

        // The job store and its index on the test's database: an enqueued build is a row the move can find
        _jobsContext = _db.NewContext();
        _jobs = new RecordingBuildJobs(_jobsContext);
        _artifacts = TestPorts.Artifacts(_wrapper);
        _ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(Settings()), NullLogger<DdbManager>.Instance,
            _wrapper);

        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);
        _services = new ObjectServicesBuilder(_db.NewContext())
            .WithSettings(TestSettings.Options(Settings()))
            .WithDdbManager(_ddbManager)
            .WithDatasets(datasets.Object)
            .WithAuthManager(auth.Object)
            .WithDdbWrapper(_wrapper)
            .WithBuildArtifactResolver(_artifacts)
            .WithBackgroundJobs(_jobs)
            .WithJobIndexQuery(new JobIndexQuery(_jobsContext))
            .Build();
    }

    [TearDown]
    public void TearDown()
    {
        _artifacts.Dispose();
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        _wrapper.ReleaseConnections(_other.DatasetFolderPath);
        _jobsContext.Dispose();
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    private AppSettings Settings() => new() { DatasetsPath = _root, EnableStorageLimiter = false };

    private DDB NewDataset(Guid internalRef)
    {
        var folder = Path.Combine(_root, Org, internalRef.ToString());
        Directory.CreateDirectory(folder);
        var ddb = new DDB(folder, _wrapper);
        ddb.Init();
        return ddb;
    }

    // A GeoTIFF uploaded at `path`, with the build the upload queues for it
    private async Task UploadAsync(string path)
    {
        var local = Path.Combine(_ddb.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.Copy(_geoRaster, local);
        _ddb.AddRaw(path);
        var queued = await TestJobs.Scheduler(_jobs, artifacts: _artifacts)
            .QueueAddedAsync(new BuildTarget(_ddb, new DatasetKey(Org, _ref), Org, Ds), [path]);
        queued.Select(b => b.Path).ShouldBe([path]);
    }

    private BuildState StateOf(IDDB ddb, string path) => _artifacts.GetBuild(ddb, path).Build!.State;

    // The builds no worker has started run now, as the build job runs them, on the dataset they were queued in
    private void RunQueuedBuilds()
    {
        var builds = TestJobs.DdbJobs(_ddbManager);
        foreach (var job in _jobs.Waiting())
        {
            var ddb = job.Meta.DsSlug == Ds ? _ddb : _other;
            builds.BuildNow(ddb, job.Meta.Path, false, null);
            _jobs.Ended(job.Id);
        }
    }

    [Test]
    public async Task AFileRenamedWhileItsBuildWaits_IsBuiltAtItsNewPath()
    {
        await UploadAsync("ren/b.tif");
        var first = _jobs.Waiting().Single();

        await _services.Commands.MoveAsync(Org, Ds, "ren/b.tif", "ren/b2.tif");

        // The build of the old path never runs; one build waits for the new path
        _jobs.StateOf(first.Id).ShouldBe(JobStatus.Deleted);
        _jobs.Waiting().Select(j => j.Meta.Path).ShouldBe(["ren/b2.tif"]);

        RunQueuedBuilds();
        StateOf(_ddb, "ren/b2.tif").ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task AFolderMovedWhileTheBuildsOfItsFilesWait_HasItsFilesBuiltAtTheirNewPaths()
    {
        await UploadAsync("f/a.tif");
        await UploadAsync("f/sub/c.tif");
        var before = _jobs.Waiting().Select(j => j.Id).ToArray();

        await _services.Commands.MoveAsync(Org, Ds, "f", "g");

        before.ShouldAllBe(id => _jobs.StateOf(id) == JobStatus.Deleted);
        _jobs.Waiting().Select(j => j.Meta.Path).Order(StringComparer.Ordinal).ShouldBe(["g/a.tif", "g/sub/c.tif"]);

        RunQueuedBuilds();
        StateOf(_ddb, "g/a.tif").ShouldBe(BuildState.Complete);
        StateOf(_ddb, "g/sub/c.tif").ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task AFileTransferredToAnotherDatasetWhileItsBuildWaits_IsBuiltThere()
    {
        await UploadAsync("t/b.tif");
        var first = _jobs.Waiting().Single();

        await _services.Transfers.TransferAsync(Org, Ds, "t/b.tif", Org, OtherDs, "in/b.tif");

        _jobs.StateOf(first.Id).ShouldBe(JobStatus.Deleted);
        _jobs.Waiting().Select(j => (j.Meta.DsSlug, j.Meta.Path)).ShouldBe([(OtherDs, "in/b.tif")]);

        RunQueuedBuilds();
        StateOf(_other, "in/b.tif").ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task ABuildThatStartedBeforeTheRename_EndsWithoutFailing_AndTheFileIsBuiltAtItsNewPath()
    {
        await UploadAsync("run/b.tif");
        var first = _jobs.Waiting().Single();
        // A worker took it: the move cannot withdraw it
        _jobs.Start(first.Id);

        await _services.Commands.MoveAsync(Org, Ds, "run/b.tif", "run/b2.tif");

        _jobs.StateOf(first.Id).ShouldBe(JobStatus.Processing);
        // The build runs on the path it was queued for, which the index no longer has
        Should.NotThrow(() => TestJobs.DdbJobs(_ddbManager).BuildNow(_ddb, "run/b.tif", false, null));
        _jobs.Ended(first.Id);

        RunQueuedBuilds();
        StateOf(_ddb, "run/b2.tif").ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task ABuiltFileRenamed_IsNotBuiltAgain()
    {
        await UploadAsync("done/b.tif");
        RunQueuedBuilds();
        StateOf(_ddb, "done/b.tif").ShouldBe(BuildState.Complete);

        await _services.Commands.MoveAsync(Org, Ds, "done/b.tif", "done/b2.tif");

        _jobs.Waiting().ShouldBeEmpty();
        StateOf(_ddb, "done/b2.tif").ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task ADeletedFileWhoseBuildWaits_HasItsBuildWithdrawn()
    {
        await UploadAsync("del/b.tif");
        var first = _jobs.Waiting().Single();

        await _services.Commands.DeleteAsync(Org, Ds, ["del/b.tif"]);

        _jobs.StateOf(first.Id).ShouldBe(JobStatus.Deleted);
        _jobs.Waiting().ShouldBeEmpty();
    }
}
