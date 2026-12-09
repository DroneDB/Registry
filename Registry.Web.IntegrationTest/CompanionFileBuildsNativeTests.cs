using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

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
    private JobIndexQuery _jobIndex = null!;
    private Guid _internalRef;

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
        var internalRef = _internalRef = Guid.NewGuid();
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
        var jobIndex = _jobIndex = new JobIndexQuery(_jobsContext);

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
    private void BuiltShapefile(string folder) =>
        AddAndBuild(folder, "line", extension => File.Copy(Path.Combine(_downloads, "line" + extension),
            Path.Combine(_ddb.DatasetFolderPath, folder, "line" + extension)));

    // The shapefile `folder`/`name` with its .shx, .dbf and .prj, each written by `write` (given the extension), indexed
    // and built
    private void AddAndBuild(string folder, string name, Action<string> write)
    {
        Directory.CreateDirectory(Path.Combine(_ddb.DatasetFolderPath, folder));
        foreach (var extension in Extensions)
        {
            write(extension);
            _ddb.AddRaw(folder + "/" + name + extension);
        }

        TestJobs.DdbJobs(_ddbManager).BuildNow(_ddb, folder + "/" + name + ".shp", false, null);
        StateOf(folder + "/" + name + ".shp").ShouldBe(BuildState.Complete);
    }

    // WGS 84 / UTM zone 32N, as an ESRI .prj states it
    private const string Utm32NPrj =
        "PROJCS[\"WGS_1984_UTM_Zone_32N\",GEOGCS[\"GCS_WGS_1984\",DATUM[\"D_WGS_1984\",SPHEROID[\"WGS_1984\",6378137.0,298.257223563]]," +
        "PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"]," +
        "PARAMETER[\"False_Easting\",500000.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",9.0]," +
        "PARAMETER[\"Scale_Factor\",0.9996],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

    /// <summary>
    /// The point shapefile `folder`/site in UTM zone 32N (two points in Milan, in metres), indexed and built: without its
    /// .prj its coordinates are no longer degrees, so it has no extent in WGS 84 and no place (the test data shapefiles
    /// are in degrees, which libddb keeps as WGS 84 without a .prj).
    /// </summary>
    private void BuiltProjectedShapefile(string folder)
    {
        (double X, double Y)[] points = [(514000, 5034000), (515000, 5035000)];
        var local = Path.Combine(_ddb.DatasetFolderPath, folder, "site");
        AddAndBuild(folder, "site", extension =>
        {
            switch (extension)
            {
                case ".shp": File.WriteAllBytes(local + extension, ShapefileWriter.PointShp(points)); break;
                case ".shx": File.WriteAllBytes(local + extension, ShapefileWriter.PointShx(points)); break;
                case ".dbf": File.WriteAllBytes(local + extension, ShapefileWriter.IdDbf(points.Length)); break;
                default: File.WriteAllText(local + extension, Utm32NPrj); break;
            }
        });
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

    // ---------------------------------------------------------------------
    // A build queued for a companion file builds the main file
    // ---------------------------------------------------------------------

    private BuildTarget Target => new(_ddb, new DatasetKey(Org, _internalRef), Org, Ds);

    // The .dbf of the built shapefile v/line is uploaded again: libddb drops the build of the .shp, and the upload queues
    // the build of the .dbf (a buildable file of the upload), which builds the .shp
    private async Task<RecordedJob> DbfUploadedAgainAsync()
    {
        BuiltShapefile("v");
        await _services.Commands.DeleteAsync(Org, Ds, ["v/line.dbf"]);
        RunQueuedBuilds();
        StateOf("v/line.shp").ShouldBe(BuildState.Complete);

        File.Copy(Path.Combine(_downloads, "line.dbf"), Path.Combine(_ddb.DatasetFolderPath, "v/line.dbf"));
        _ddb.AddRaw("v/line.dbf");
        await TestJobs.Scheduler(_jobs, artifacts: _artifacts, jobIndex: _jobIndex).QueueAddedAsync(Target, ["v/line.dbf"]);

        StateOf("v/line.shp").ShouldBe(BuildState.None, "the add of the .dbf dropped the build made without it");
        return _jobs.Waiting().ShouldHaveSingleItem();
    }

    // The listing of the folder v: the build status of each file
    private async Task<string?[]> ListedStatusesAsync(params string[] paths)
    {
        var listing = (await _services.Queries.ListAsync(Org, Ds, "v")).ToArray();
        await _statuses.AnnotateAsync(Org, Ds, _ddb, listing);
        var listed = listing.ToDictionary(e => e.Path, e => e.BuildStatus);
        return [.. paths.Select(p => listed[p])];
    }

    /// <summary>
    /// The task that builds the .shp after its .dbf came again is queued for the .dbf: the .shp is "queued", then
    /// "building", then built, and the .dbf has no status of its own (red before: the .shp was "notBuilt" while the task
    /// waited and ran, and the Hub offered to build it once more).
    /// </summary>
    [Test]
    public async Task TheBuildQueuedForAnUploadedDbf_IsTheTaskOfItsShapefile_QueuedThenBuilding()
    {
        var task = await DbfUploadedAgainAsync();
        task.Meta.Path.ShouldBe("v/line.dbf");

        (await ListedStatusesAsync("v/line.shp", "v/line.dbf")).ShouldBe(["queued", null]);

        _jobs.Start(task.Id);
        (await ListedStatusesAsync("v/line.shp", "v/line.dbf")).ShouldBe(["building", null]);
        (await StatusOf("v/line.shp")).ShouldBe("building", "the status of one entry reads the same tasks");

        TestJobs.DdbJobs(_ddbManager).BuildNow(_ddb, task.Meta.Path, false, null);
        _jobs.Ended(task.Id);
        StateOf("v/line.shp").ShouldBe(BuildState.Complete);
        (await ListedStatusesAsync("v/line.shp", "v/line.dbf")).ShouldBe([null, null]);
    }

    /// <summary>Once that task is gone without a build, nothing builds the .shp: it is "notBuilt" again.</summary>
    [Test]
    public async Task TheBuildQueuedForAnUploadedDbf_Deleted_LeavesItsShapefileNotBuilt()
    {
        var task = await DbfUploadedAgainAsync();

        _jobs.Delete(task.Id).ShouldBeTrue();

        (await ListedStatusesAsync("v/line.shp", "v/line.dbf")).ShouldBe(["notBuilt", null]);
    }

    // ---------------------------------------------------------------------
    // A deleted companion file is gone from the disk when libddb reads the main file again
    // ---------------------------------------------------------------------

    private Entry ShapefileEntry() => _ddb.GetEntry("v/line.shp").ShouldNotBeNull();

    private static bool HasGeometry(JsonElement? geometry) =>
        geometry is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

    private static bool HasMember(JsonElement element, string name) => element.TryGetProperty(name, out var _);

    // The layers libddb read from the .shp
    private static JsonElement[] LayersOf(Entry entry) =>
        entry.Properties?.TryGetValue("vector", out var vector) == true &&
        vector.ValueKind == JsonValueKind.Object && vector.TryGetProperty("layers", out var layers) &&
        layers.ValueKind == JsonValueKind.Array
            ? [.. layers.EnumerateArray()]
            : [];

    // No trash sibling of a deleted file is left in the folder v
    private void NothingSetAsideIsLeft() =>
        Directory.GetFiles(Path.Combine(_ddb.DatasetFolderPath, "v")).Select(Path.GetFileName)
            .ShouldNotContain(name => name!.Contains(".trash-", StringComparison.Ordinal));

    /// <summary>
    /// Without its .prj the shapefile has no coordinate system: its entry loses the extent, the place and the footprint
    /// read with the .prj, and one build of it is queued (red before: the .prj was still on the disk when libddb read the
    /// .shp again inside the removal, so the entry kept its place in Milan while WFS served empty coordinates).
    /// </summary>
    [Test]
    public async Task ThePrjDeleted_TheShapefileLosesItsExtentAndItsPlace_AndOneBuildIsQueued()
    {
        BuiltProjectedShapefile("v");
        var before = _ddb.GetEntry("v/site.shp").ShouldNotBeNull();
        HasGeometry(before.PointGeometry).ShouldBeTrue("built with its .prj, the shapefile has a place");
        HasGeometry(before.PolygonGeometry).ShouldBeTrue();
        LayersOf(before).ShouldContain(layer => HasMember(layer, "extent"));

        await _services.Commands.DeleteAsync(Org, Ds, ["v/site.prj"]);

        File.Exists(Path.Combine(_ddb.DatasetFolderPath, "v/site.prj")).ShouldBeFalse();
        NothingSetAsideIsLeft();
        var after = _ddb.GetEntry("v/site.shp").ShouldNotBeNull();
        HasGeometry(after.PointGeometry).ShouldBeFalse("no coordinate system, no place");
        HasGeometry(after.PolygonGeometry).ShouldBeFalse("no coordinate system, no footprint");
        var layer = LayersOf(after).ShouldHaveSingleItem("the layer is still read, without the .prj");
        HasMember(layer, "extent").ShouldBeFalse("no extent in WGS 84 without a coordinate system");
        HasMember(layer, "featureCount").ShouldBeTrue();
        _jobs.Waiting().Select(j => j.Meta.Path).ShouldBe(["v/site.shp"]);
        (await StatusOf("v/site.shp")).ShouldBe("queued");
    }

    /// <summary>
    /// Without its .shx GDAL cannot open the shapefile: its entry loses the layers and the place read with the .shx, and
    /// its build waits for the .shx (red before: the entry kept its layer and feature count while it said "Waiting for
    /// files").
    /// </summary>
    [Test]
    public async Task TheShxDeleted_TheShapefileWaitsForItWithoutTheLayersReadWithIt()
    {
        BuiltShapefile("v");
        LayersOf(ShapefileEntry()).ShouldContain(layer => HasMember(layer, "featureCount"));

        await _services.Commands.DeleteAsync(Org, Ds, ["v/line.shx"]);

        NothingSetAsideIsLeft();
        var after = ShapefileEntry();
        LayersOf(after).ShouldBeEmpty("GDAL opens no layer of a shapefile without its .shx");
        HasGeometry(after.PointGeometry).ShouldBeFalse();
        HasGeometry(after.PolygonGeometry).ShouldBeFalse();

        RunQueuedBuilds();
        var listed = new EntryDto { Path = "v/line.shp", Type = EntryType.Vector };
        await _statuses.AnnotateAsync(Org, Ds, _ddb, [listed]);
        listed.BuildStatus.ShouldBe("pending");
        listed.BuildMissingDependencies.ShouldBe(["v/line.shx"]);
        listed.BuildAwaitingFiles.ShouldBe(true);
    }
}
