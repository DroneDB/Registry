using System;
using System.Collections.Generic;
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
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb and the real file system: a folder made with New folder is in the index and nowhere on the
/// disk. Moving, renaming, copying or transferring it works like any folder and leaves it in the index under its new
/// path; a folder with files moves its files.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~EmptyFolderNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class EmptyFolderNativeTests
{
    private const string Org = "org";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private DdbManager _ddbManager = null!;
    private DDB _source = null!;
    private DDB _destination = null!;
    private Mock<IDatasetResolver> _datasets = null!;
    private ObjectServices _services = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "emptyfolder-" + Guid.NewGuid().ToString("N"));
        var sourceRef = Guid.NewGuid();
        var destinationRef = Guid.NewGuid();
        _source = NewDataset(Path.Combine(_root, Org, sourceRef.ToString()));
        _destination = NewDataset(Path.Combine(_root, Org, destinationRef.ToString()));

        _db = TestDb.CreateFile<RegistryContext>();
        await using (var context = _db.NewContext())
        {
            var org = Seed.Organization(context, Org);
            var sourceDs = Seed.Dataset(context, org, "src", sourceRef);
            var destinationDs = Seed.Dataset(context, org, "dst", destinationRef);
            await context.SaveChangesAsync();

            _datasets = new Mock<IDatasetResolver>();
            foreach (var dataset in new[] { sourceDs, destinationDs })
                _datasets.Setup(u => u.GetDatasetAsync(Org, dataset.Slug, It.IsAny<bool>(), It.IsAny<bool>(),
                    It.IsAny<CancellationToken>())).ReturnsAsync(dataset);
        }

        _ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(Settings()),
            NullLogger<DdbManager>.Instance, _wrapper);

        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);
        _services = new ObjectServicesBuilder(_db.NewContext())
            .WithSettings(TestSettings.Options(Settings()))
            .WithDdbManager(_ddbManager)
            .WithDatasets(_datasets.Object)
            .WithAuthManager(auth.Object)
            .WithDdbWrapper(_wrapper)
            .WithBuildArtifactResolver(TestPorts.Artifacts(_wrapper))
            .Build();
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var folder in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
                     .Where(d => File.Exists(Path.Combine(d, ".ddb", "dbase.sqlite"))))
            _wrapper.ReleaseConnections(folder);
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    private AppSettings Settings() => new() { DatasetsPath = _root, EnableStorageLimiter = false };

    private DDB NewDataset(string folder)
    {
        Directory.CreateDirectory(folder);
        var ddb = new DDB(folder, _wrapper);
        ddb.Init();
        return ddb;
    }

    // A folder as New folder makes it: indexed, with nothing on the disk
    private async Task NewFolderAsync(string path)
    {
        await _services.Commands.CreateFolderAsync(Org, "src", path);
        Directory.Exists(Path.Combine(_source.DatasetFolderPath, path)).ShouldBeFalse($"'{path}' is on the disk");
        _source.GetEntry(path)!.Type.ShouldBe(EntryType.Directory);
    }

    private void AddFile(string path, string content)
    {
        var local = Path.Combine(_source.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        _source.AddRaw(path);
    }

    private static string Local(DDB ddb, string path) => Path.Combine(ddb.DatasetFolderPath, path);

    [Test]
    public async Task Rename_OfAnEmptyFolder_KeepsItInTheIndexUnderTheNewPath()
    {
        await NewFolderAsync("empty");

        var moved = await _services.Commands.MoveAsync(Org, "src", "empty", "renamed");

        moved.Path.ShouldBe("renamed");
        moved.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("renamed")!.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("empty").ShouldBeNull();
        Directory.Exists(Local(_source, "renamed")).ShouldBeFalse("the move invented a folder on the disk");
    }

    [Test]
    public async Task Move_OfAnEmptyFolderIntoAnotherEmptyFolder_KeepsItInTheIndex()
    {
        await NewFolderAsync("empty");
        await NewFolderAsync("target");

        await _services.Commands.MoveAsync(Org, "src", "empty", "target/empty");

        _source.GetEntry("target/empty")!.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("empty").ShouldBeNull();
        Directory.Exists(Local(_source, "target")).ShouldBeFalse();
    }

    [Test]
    public async Task Move_OfAnEmptyFolderWithEmptySubfolders_MovesTheWholeTree()
    {
        await NewFolderAsync("tree");
        await NewFolderAsync("tree/inner");

        await _services.Commands.MoveAsync(Org, "src", "tree", "grown");

        _source.GetEntry("grown")!.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("grown/inner")!.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("tree").ShouldBeNull();
        _source.GetEntry("tree/inner").ShouldBeNull();
    }

    [Test]
    public async Task Move_OfAFolderWithFiles_MovesTheFilesOnTheDisk()
    {
        AddFile("full/a.txt", "a");
        AddFile("full/sub/b.txt", "b");

        await _services.Commands.MoveAsync(Org, "src", "full", "moved");

        File.ReadAllText(Local(_source, "moved/a.txt")).ShouldBe("a");
        File.ReadAllText(Local(_source, "moved/sub/b.txt")).ShouldBe("b");
        Directory.Exists(Local(_source, "full")).ShouldBeFalse();
        _source.GetEntry("moved/a.txt").ShouldNotBeNull();
        _source.GetEntry("moved/sub/b.txt").ShouldNotBeNull();
        _source.GetEntry("full/a.txt").ShouldBeNull();
    }

    [Test]
    public async Task Move_OfAnEmptyFolderOntoAName_IsRefusedAndChangesNothing()
    {
        await NewFolderAsync("empty");
        AddFile("taken.txt", "x");

        await Should.ThrowAsync<NameClashException>(() => _services.Commands.MoveAsync(Org, "src", "empty", "taken.txt"));

        _source.GetEntry("empty")!.Type.ShouldBe(EntryType.Directory);
        File.ReadAllText(Local(_source, "taken.txt")).ShouldBe("x");
    }

    [Test]
    public async Task Copy_OfAnEmptyFolder_KeepsBothInTheIndex()
    {
        await NewFolderAsync("empty");

        var copy = await _services.Transfers.CopyAsync(Org, "src", "empty", "twin");

        copy.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("empty")!.Type.ShouldBe(EntryType.Directory);
        _source.GetEntry("twin")!.Type.ShouldBe(EntryType.Directory);
        LeftOvers(_source).ShouldBeEmpty();
    }

    [Test]
    public async Task Transfer_OfAnEmptyFolder_ArrivesInTheDestinationIndex([Values] bool keepSource)
    {
        await NewFolderAsync("empty");

        await _services.Transfers.TransferAsync(Org, "src", "empty", Org, "dst", "arrived", keepSource: keepSource);

        _destination.GetEntry("arrived")!.Type.ShouldBe(EntryType.Directory);
        (_source.GetEntry("empty") != null).ShouldBe(keepSource);
        LeftOvers(_source).ShouldBeEmpty();
        LeftOvers(_destination).ShouldBeEmpty();
    }

    // What a placement leaves behind when it fails: temporary and trash siblings
    private static List<string> LeftOvers(DDB ddb) =>
        [.. Directory.EnumerateFileSystemEntries(ddb.DatasetFolderPath, "*", SearchOption.AllDirectories)
            .Where(p => p.Contains(".copying-") || p.Contains(".trash-"))];
}
