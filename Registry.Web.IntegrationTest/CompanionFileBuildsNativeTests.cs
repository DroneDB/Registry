using System;
using System.IO;
using System.Linq;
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
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: a companion file of a shapefile (.dbf, .shx, .prj) that is deleted or moved makes libddb read
/// the .shp again and drop its build, and neither the remove nor the move says which entries changed. The shapefile
/// then had no build and no task, while the listing said "queued" and the Hub "This file is queued for processing":
/// nothing built it until a Build click or a rescan (WFS answered "Run dataset build first"). Now the remove and the
/// move check the files of the folders they touched and queue one build of the .shp; the listing says "queued" only
/// while that task exists, and "notBuilt" for a shapefile that nothing builds.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~CompanionFileBuildsNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
[Category(TestCategories.Network)]
public class CompanionFileBuildsNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private static readonly string[] Extensions = [".shp", ".shx", ".dbf", ".prj"];

    private readonly NativeDdbWrapper _wrapper = new();
    private string _downloads = null!;
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private RegistryContext _jobsContext = null!;
    private RecordingBuildJobs _jobs = null!;
    private DdbManager _ddbManager = null!;
    private BuildArtifactResolver _artifacts = null!;
    private DDB _ddb = null!;
    private ObjectServices _services = null!;
    private BuildStatusService _statuses = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _downloads = Path.Combine(Path.GetTempPath(), nameof(CompanionFileBuildsNativeTests));
        foreach (var extension in Extensions)
            TestDownloadCache.GetOrDownload(TestData.Url("vector/shapefile/line" + extension), _downloads);
    }

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "companionbuilds-" + Guid.NewGuid().ToString("N"));
        var internalRef = Guid.NewGuid();
        var folder = Path.Combine(_root, Org, internalRef.ToString());
        Directory.CreateDirectory(folder);
        _ddb = new DDB(folder, _wrapper);
        _ddb.Init();

        _db = TestDb.CreateFile<RegistryContext>();
        var datasets = new Mock<IDatasetResolver>();
        await using (var context = _db.NewContext())
        {
            var org = Seed.Organization(context, Org);
            var dataset = Seed.Dataset(context, org, Ds, internalRef);
            await context.SaveChangesAsync();
            datasets.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(dataset);
        }

        // The job store and its index on the test's database: a queued build is a row the listing and the scheduler find
        _jobsContext = _db.NewContext();
        _jobs = new RecordingBuildJobs(_jobsContext);
        _artifacts = TestPorts.Artifacts(_wrapper);
        var settings = new AppSettings { DatasetsPath = _root, EnableStorageLimiter = false };
        _ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(settings), NullLogger<DdbManager>.Instance,
            _wrapper);
        var jobIndex = new JobIndexQuery(_jobsContext);

        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);
        _services = new ObjectServicesBuilder(_db.NewContext())
            .WithSettings(TestSettings.Options(settings))
            .WithDdbManager(_ddbManager)
            .WithDatasets(datasets.Object)
            .WithAuthManager(auth.Object)
            .WithDdbWrapper(_wrapper)
            .WithBuildArtifactResolver(_artifacts)
            .WithBackgroundJobs(_jobs)
            .WithJobIndexQuery(jobIndex)
            .Build();
        _statuses = new BuildStatusService(jobIndex, _artifacts, TestPorts.Urls(),
            NullLogger<BuildStatusService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _artifacts.Dispose();
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        _jobsContext.Dispose();
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    // The shapefile `folder`/line with its .shx, .dbf and .prj, indexed and built
    private void BuiltShapefile(string folder)
    {
        Directory.CreateDirectory(Path.Combine(_ddb.DatasetFolderPath, folder));
        foreach (var extension in Extensions)
        {
            var path = folder + "/line" + extension;
            File.Copy(Path.Combine(_downloads, "line" + extension), Path.Combine(_ddb.DatasetFolderPath, path));
            _ddb.AddRaw(path);
        }

        TestJobs.DdbJobs(_ddbManager).BuildNow(_ddb, folder + "/line.shp", false, null);
        StateOf(folder + "/line.shp").ShouldBe(BuildState.Complete);
    }

    private BuildState StateOf(string path) => _artifacts.GetBuild(_ddb, path).Build!.State;

    private Task<string?> StatusOf(string path) =>
        _statuses.GetStatusAsync(Org, Ds, _ddb, path, EntryType.Vector);

    // The builds no worker has started run now, as the build job runs them
    private void RunQueuedBuilds()
    {
        var builds = TestJobs.DdbJobs(_ddbManager);
        foreach (var job in _jobs.Waiting())
        {
            builds.BuildNow(_ddb, job.Meta.Path, false, null);
            _jobs.Ended(job.Id);
        }
    }

    [TestCase(".dbf")]
    [TestCase(".prj")]
    public async Task ACompanionFileDeleted_QueuesOneBuildOfItsShapefile_WhichIsQueuedUntilItIsBuilt(string companion)
    {
        BuiltShapefile("v");
        (await StatusOf("v/line.shp")).ShouldBeNull("built");

        await _services.Commands.DeleteAsync(Org, Ds, ["v/line" + companion]);

        // libddb dropped the build; one task builds it again, and the listing says so
        StateOf("v/line.shp").ShouldBe(BuildState.None);
        _jobs.Waiting().Select(j => j.Meta.Path).ShouldBe(["v/line.shp"]);
        (await StatusOf("v/line.shp")).ShouldBe("queued");

        RunQueuedBuilds();
        StateOf("v/line.shp").ShouldBe(BuildState.Complete);
        (await StatusOf("v/line.shp")).ShouldBeNull("built again, without the file deleted");
    }

    /// <summary>The .shx is required: the build queued for the .shp waits for it, and says which file it needs.</summary>
    [Test]
    public async Task TheShxDeleted_QueuesOneBuildOfItsShapefile_WhichWaitsForTheShx()
    {
        BuiltShapefile("v");

        await _services.Commands.DeleteAsync(Org, Ds, ["v/line.shx"]);

        _jobs.Waiting().Select(j => j.Meta.Path).ShouldBe(["v/line.shp"]);
        RunQueuedBuilds();
        (await StatusOf("v/line.shp")).ShouldBe("pending");
    }

    /// <summary>
    /// The .dbf moved from one shapefile's folder to another's: the shapefile that lost it and the one that got it are
    /// each built once.
    /// </summary>
    [Test]
    public async Task ADbfMovedToTheFolderOfAnotherShapefile_BuildsBothShapefilesOnce()
    {
        BuiltShapefile("a");
        BuiltShapefile("b");
        await _services.Commands.DeleteAsync(Org, Ds, ["b/line.dbf"]);
        RunQueuedBuilds();
        StateOf("b/line.shp").ShouldBe(BuildState.Complete);

        await _services.Commands.MoveAsync(Org, Ds, "a/line.dbf", "b/line.dbf");

        _jobs.Waiting().Select(j => j.Meta.Path).Order(StringComparer.Ordinal).ShouldBe(["a/line.shp", "b/line.shp"]);
        RunQueuedBuilds();
        StateOf("a/line.shp").ShouldBe(BuildState.Complete);
        StateOf("b/line.shp").ShouldBe(BuildState.Complete);
    }

    /// <summary>A shapefile whose build nothing queues is "notBuilt", never "queued".</summary>
    [Test]
    public async Task AShapefileWithoutABuildOrATask_IsNotBuilt()
    {
        BuiltShapefile("v");
        await _services.Commands.DeleteAsync(Org, Ds, ["v/line.dbf"]);
        var queued = _jobs.Waiting().Single();

        _jobs.Delete(queued.Id).ShouldBeTrue();

        (await StatusOf("v/line.shp")).ShouldBe("notBuilt");
    }

    [Test]
    public async Task AFileDeletedBesideABuiltShapefileOfAnotherName_BuildsNothing()
    {
        BuiltShapefile("v");
        File.WriteAllText(Path.Combine(_ddb.DatasetFolderPath, "v", "notes.txt"), "notes");
        _ddb.AddRaw("v/notes.txt");

        await _services.Commands.DeleteAsync(Org, Ds, ["v/notes.txt"]);

        _jobs.Waiting().ShouldBeEmpty();
        StateOf("v/line.shp").ShouldBe(BuildState.Complete);
    }
}
