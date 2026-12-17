using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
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
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb and the real file system: a file cannot hold anything, so a request that places an entry below
/// a file (<c>b.txt/x/a.txt</c>, <c>b.txt/a.txt</c>) is refused with 409 and a message that names the file, before
/// anything is written: a move, a copy, a new folder and a transfer leave the index and the disk of both datasets as
/// they were. The move answered 500 (the disk refused to create the folder <c>b.txt/x</c>).
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~PlacementUnderAFileNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class PlacementUnderAFileNativeTests
{
    private const string Org = "org";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private DDB _source = null!;
    private DDB _destination = null!;
    private ObjectServices _services = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "underafile-" + Guid.NewGuid().ToString("N"));
        var sourceRef = Guid.NewGuid();
        var destinationRef = Guid.NewGuid();
        _source = NewDataset(Path.Combine(_root, Org, sourceRef.ToString()));
        _destination = NewDataset(Path.Combine(_root, Org, destinationRef.ToString()));

        _db = TestDb.CreateFile<RegistryContext>();
        var datasets = new Mock<IDatasetResolver>();
        await using (var context = _db.NewContext())
        {
            var org = Seed.Organization(context, Org);
            var sourceDs = Seed.Dataset(context, org, "src", sourceRef);
            var destinationDs = Seed.Dataset(context, org, "dst", destinationRef);
            await context.SaveChangesAsync();

            foreach (var dataset in new[] { sourceDs, destinationDs })
                datasets.Setup(u => u.GetDatasetAsync(Org, dataset.Slug, It.IsAny<bool>(), It.IsAny<bool>(),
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

        AddFile(_source, "a.txt", "a");
        AddFile(_source, "b.txt", "b");
        AddFile(_destination, "b.txt", "other b");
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

    private static void AddFile(DDB ddb, string path, string content)
    {
        var local = Path.Combine(ddb.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        ddb.AddRaw(path);
    }

    // What the index lists and what the disk holds (the index folder aside), in a stable order
    private static List<string> State(DDB ddb) =>
    [
        .. ddb.FindSummaries(EntryQuery.All).Select(e => $"index:{e.Path}:{e.Type}").Order(StringComparer.Ordinal),
        .. Directory.EnumerateFileSystemEntries(ddb.DatasetFolderPath, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(ddb.DatasetFolderPath, p).Replace('\\', '/'))
            .Where(p => !p.StartsWith(".ddb", StringComparison.Ordinal))
            .Select(p => File.Exists(Path.Combine(ddb.DatasetFolderPath, p))
                ? $"disk:{p}:{File.ReadAllText(Path.Combine(ddb.DatasetFolderPath, p))}"
                : $"disk:{p}/")
            .Order(StringComparer.Ordinal)
    ];

    private async Task RefusedAsync(string destination, Func<Task> request)
    {
        var source = State(_source);
        var target = State(_destination);

        var refusal = await Should.ThrowAsync<ConflictException>(request);

        refusal.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        refusal.NoRetry.ShouldBeTrue();
        refusal.Message.ShouldBe($"Cannot place '{destination}': 'b.txt' is a file, not a folder");
        refusal.ShouldNotBeOfType<NameClashException>("no replace makes the path possible");
        State(_source).ShouldBe(source);
        State(_destination).ShouldBe(target);
    }

    [TestCase("b.txt/x/a.txt")]
    [TestCase("b.txt/a.txt")]
    public Task Move_BelowAFile_IsRefusedAndChangesNothing(string destination) =>
        RefusedAsync(destination, () => _services.Commands.MoveAsync(Org, "src", "a.txt", destination));

    [TestCase("b.txt/x/a.txt")]
    [TestCase("b.txt/a.txt")]
    public Task Copy_BelowAFile_IsRefusedAndChangesNothing(string destination) =>
        RefusedAsync(destination, () => _services.Transfers.CopyAsync(Org, "src", "a.txt", destination));

    [TestCase("b.txt/x")]
    [TestCase("b.txt/x/y")]
    public Task NewFolder_BelowAFile_IsRefusedAndChangesNothing(string destination) =>
        RefusedAsync(destination, () => _services.Commands.CreateFolderAsync(Org, "src", destination));

    [Test]
    public Task Transfer_BelowAFileOfTheDestination_IsRefusedAndChangesNothing([Values] bool keepSource) =>
        RefusedAsync("b.txt/x/a.txt", () => _services.Transfers.TransferAsync(Org, "src", "a.txt", Org, "dst",
            "b.txt/x/a.txt", keepSource: keepSource));

    // A file the index does not list (copied in by hand, an interrupted write) cannot hold anything either
    [Test]
    public async Task Move_BelowAFileOnlyOnTheDisk_IsRefused()
    {
        await File.WriteAllTextAsync(Path.Combine(_source.DatasetFolderPath, "loose.txt"), "loose");

        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            _services.Commands.MoveAsync(Org, "src", "a.txt", "loose.txt/a.txt"));

        refusal.Message.ShouldBe("Cannot place 'loose.txt/a.txt': 'loose.txt' is a file, not a folder");
        File.ReadAllText(Path.Combine(_source.DatasetFolderPath, "a.txt")).ShouldBe("a");
        _source.GetEntry("a.txt").ShouldNotBeNull();
    }

    // The rule reads the folders above the name only: below a folder the request goes on as before
    [Test]
    public async Task Move_BelowAFolder_StillWorks()
    {
        AddFile(_source, "album/c.txt", "c");

        var moved = await _services.Commands.MoveAsync(Org, "src", "a.txt", "album/x/a.txt");

        moved.Path.ShouldBe("album/x/a.txt");
        File.ReadAllText(Path.Combine(_source.DatasetFolderPath, "album", "x", "a.txt")).ShouldBe("a");
    }
}
