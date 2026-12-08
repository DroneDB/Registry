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
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb and the real file system: deleting a folder (one delete or a batch) removes it from the index and
/// from the disk, with its files, its sub-folders and anything else in it, so its name is free again. The folder stayed
/// on the disk, empty, after its files were deleted, and the name rule, which finds a folder that is only on the disk,
/// refused to create it again or to move something to its name ("already exists") while the listing did not show it.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~FolderDeleteNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class FolderDeleteNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private DDB _ddb = null!;
    private ObjectServices _services = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "folderdelete-" + Guid.NewGuid().ToString("N"));
        var internalRef = Guid.NewGuid();
        var folder = Path.Combine(_root, Org, internalRef.ToString());
        Directory.CreateDirectory(folder);
        _ddb = new DDB(folder, _wrapper);
        _ddb.Init();

        _db = TestDb.CreateFile<RegistryContext>();
        var datasets = new Mock<IDatasetResolver>();
        await using (var context = _db.NewContext())
        {
            var dataset = Seed.Dataset(context, Seed.Organization(context, Org), Ds, internalRef);
            await context.SaveChangesAsync();
            datasets.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(dataset);
        }

        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);
        _services = new ObjectServicesBuilder(_db.NewContext())
            .WithSettings(TestSettings.Options(Settings()))
            .WithDdbManager(new DdbManager(TestSettings.Options<StorageOptions>(Settings()),
                NullLogger<DdbManager>.Instance, _wrapper))
            .WithDatasets(datasets.Object)
            .WithAuthManager(auth.Object)
            .WithDdbWrapper(_wrapper)
            .WithBuildArtifactResolver(TestPorts.Artifacts(_wrapper))
            .Build();
    }

    [TearDown]
    public void TearDown()
    {
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    private AppSettings Settings() => new() { DatasetsPath = _root, EnableStorageLimiter = false };

    // A file as an upload leaves it: on the disk, with the folders above it, and in the index
    private void Upload(string path, string content)
    {
        var local = Local(path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        _ddb.AddRaw(path);
    }

    private string Local(string path) => Path.Combine(_ddb.DatasetFolderPath, path);

    private Task DeleteAsync(string path, bool batch) => batch
        ? _services.Commands.DeleteBatchAsync(Org, Ds, [path])
        : _services.Commands.DeleteAsync(Org, Ds, [path]);

    private void Gone(string path)
    {
        _ddb.GetEntry(path).ShouldBeNull();
        _ddb.FindSummaries(EntryQuery.Under(path)).ShouldBeEmpty();
        Directory.Exists(Local(path)).ShouldBeFalse($"'{path}' is still on the disk");
        DatasetEntryLookup.FindExisting(_ddb, path).ShouldBeNull();
    }

    [Test]
    public async Task AFolderDeletedWithAFileInside_CanBeCreatedAgain([Values] bool batch)
    {
        await _services.Commands.CreateFolderAsync(Org, Ds, "yy");
        Upload("yy/a.txt", "a");

        await DeleteAsync("yy", batch);

        Gone("yy");
        var created = await _services.Commands.CreateFolderAsync(Org, Ds, "yy");
        created.Path.ShouldBe("yy");
        _ddb.GetEntry("yy")!.Type.ShouldBe(EntryType.Directory);
        _ddb.GetEntry("yy/a.txt").ShouldBeNull();
    }

    [Test]
    public async Task AFolderWithSubFolders_IsGoneFromTheIndexAndTheDisk([Values] bool batch)
    {
        Upload("tree/sub/deeper/a.txt", "a");
        Upload("tree/b.txt", "b");
        await _services.Commands.CreateFolderAsync(Org, Ds, "tree/empty");
        // A file the index does not list (copied in by hand): the folder goes with it
        await File.WriteAllTextAsync(Local("tree/sub/loose.txt"), "loose");

        await DeleteAsync("tree", batch);

        Gone("tree");
        (await _services.Commands.CreateFolderAsync(Org, Ds, "tree")).Path.ShouldBe("tree");
    }

    [Test]
    public async Task AfterTheDelete_SomethingCanBeMovedToTheName()
    {
        Upload("yy/a.txt", "a");
        Upload("c.txt", "c");

        await DeleteAsync("yy", batch: false);

        var moved = await _services.Commands.MoveAsync(Org, Ds, "c.txt", "yy");
        moved.Path.ShouldBe("yy");
        File.ReadAllText(Local("yy")).ShouldBe("c");
    }

    [Test]
    public async Task AfterTheDelete_AFileCanBePlacedInAFolderOfTheName()
    {
        Upload("yy/a.txt", "a");

        await DeleteAsync("yy", batch: false);

        DatasetEntryLookup.ResolveOutput(_ddb, "yy/b.txt", overwrite: false).ShouldBe("yy/b.txt");
        Upload("yy/b.txt", "b");
        _ddb.GetEntry("yy")!.Type.ShouldBe(EntryType.Directory);
        _ddb.GetEntry("yy/b.txt").ShouldNotBeNull();
        _ddb.GetEntry("yy/a.txt").ShouldBeNull();
    }

    // The delete of a file leaves the folder it is in, which the index still lists
    [Test]
    public async Task TheDeleteOfAFile_KeepsItsFolder()
    {
        Upload("yy/a.txt", "a");
        Upload("yy/b.txt", "b");

        await DeleteAsync("yy/a.txt", batch: false);

        Directory.Exists(Local("yy")).ShouldBeTrue();
        File.Exists(Local("yy/a.txt")).ShouldBeFalse();
        File.ReadAllText(Local("yy/b.txt")).ShouldBe("b");
        _ddb.GetEntry("yy")!.Type.ShouldBe(EntryType.Directory);
    }
}
