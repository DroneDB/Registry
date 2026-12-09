using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.Archives;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb and the real file system: a delete of an earlier build removed the entries of a folder and left
/// its directory on the disk, empty, and the index does not list it. A new folder at that name takes the directory as
/// it is (indexed, nothing of it deleted), and anything can be placed below it. A file at that name, and a move, a copy
/// or a transfer to it, are refused with the 409 of the name, as is every other name that is held (an indexed folder,
/// a folder that holds a file, a file the index does not list, a reserved folder, a path through a link), and nothing
/// on the disk changes: no request deletes anything that the index does not list.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~EmptyFolderLeftOnDiskNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class EmptyFolderLeftOnDiskNativeTests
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
        _root = Path.Combine(Path.GetTempPath(), "leftfolder-" + Guid.NewGuid().ToString("N"));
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
        AddFile(_source, "album/c.txt", "c");
        AddFile(_source, "b.txt", "b");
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
        var local = Local(ddb, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        ddb.AddRaw(path);
    }

    private static string Local(DDB ddb, string path) =>
        Path.Combine(ddb.DatasetFolderPath, path.Replace('/', Path.DirectorySeparatorChar));

    // The directories a delete of an earlier build left in the dataset, none of them in the index
    private static void LeaveOnTheDisk(DDB ddb, params string[] folders)
    {
        foreach (var folder in folders)
            Directory.CreateDirectory(Local(ddb, folder));
        ddb.EntryExists(folders[0].Split('/')[0]).ShouldBeFalse();
    }

    private static void ShouldStillBeOnTheDisk(DDB ddb, params string[] folders)
    {
        foreach (var folder in folders)
            Directory.Exists(Local(ddb, folder)).ShouldBeTrue($"'{folder}' is still on the disk");
    }

    private static EntryType? IndexedType(DDB ddb, string path) => ddb.GetEntry(path)?.Type;

    // What the index lists and what the disk holds (the index folder and the reserved folder of the uploads aside), in
    // a stable order
    private static List<string> State(DDB ddb) =>
    [
        .. ddb.FindSummaries(EntryQuery.All).Select(e => $"index:{e.Path}:{e.Type}").Order(StringComparer.Ordinal),
        .. Directory.EnumerateFileSystemEntries(ddb.DatasetFolderPath, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(ddb.DatasetFolderPath, p).Replace('\\', '/'))
            .Where(p => !p.StartsWith(".ddb", StringComparison.Ordinal) &&
                        !p.StartsWith(IDDB.UploadsFolderName, StringComparison.Ordinal))
            .Select(p => File.Exists(Path.Combine(ddb.DatasetFolderPath, p))
                ? $"disk:{p}:{File.ReadAllText(Path.Combine(ddb.DatasetFolderPath, p))}"
                : $"disk:{p}/")
            .Order(StringComparer.Ordinal)
    ];

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    // A new folder at the name: the directory becomes it, as it is

    [TestCase("dest")]
    [TestCase("dest", "dest/sub/deeper", "dest/other", "dest/.hidden")]
    public async Task NewFolder_AtAnEmptyFolderLeftOnTheDisk_IsIndexed_AndTheFolderStaysAsItIs(params string[] left)
    {
        LeaveOnTheDisk(_source, left);

        var created = await _services.Commands.CreateFolderAsync(Org, "src", "dest");

        created.Path.ShouldBe("dest");
        created.Type.ShouldBe(EntryType.Directory);
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, left);
        // The directories in it stay as they are, not indexed
        _source.FindSummaries(EntryQuery.Under("dest")).ShouldBeEmpty();
    }

    [Test]
    public async Task NewFolder_AtAnEmptyFolderLeftInsideATakenOne_IsIndexedTheSameWay()
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub/deeper");
        await _services.Commands.CreateFolderAsync(Org, "src", "dest");

        var created = await _services.Commands.CreateFolderAsync(Org, "src", "dest/sub");

        created.Path.ShouldBe("dest/sub");
        IndexedType(_source, "dest/sub").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, "dest/sub/deeper");
        IndexedType(_source, "dest/sub/deeper").ShouldBeNull();
    }

    [Test]
    public async Task NewFolder_AtAnEmptyFolderLeftInsideAnotherOne_IndexesBoth()
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");

        var created = await _services.Commands.CreateFolderAsync(Org, "src", "dest/sub");

        created.Path.ShouldBe("dest/sub");
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        IndexedType(_source, "dest/sub").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, "dest/sub");
    }

    [Test]
    public async Task NewFolder_InAnotherLetterCase_TakesTheFolderInItsOwnLetterCase()
    {
        LeaveOnTheDisk(_source, "dest");

        var created = await _services.Commands.CreateFolderAsync(Org, "src", "DEST");

        created.Path.ShouldBe("dest");
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        IndexedType(_source, "DEST").ShouldBeNull();
        ShouldStillBeOnTheDisk(_source, "dest");
    }

    // Below the folder left on the disk: everything is placed as in any folder, which ends up in the index

    [Test]
    public async Task Upload_IntoAnEmptyFolderLeftOnTheDisk_Works_AndTheFolderIsIndexed()
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");

        var uploaded = await _services.Manager.AddNew(Org, "src", "dest/new.txt", Content("uploaded"));

        uploaded.Path.ShouldBe("dest/new.txt");
        File.ReadAllText(Local(_source, "dest/new.txt")).ShouldBe("uploaded");
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, "dest/sub");
    }

    [TestCase("a.txt", "dest/a.txt", "dest/a.txt", "a")]
    [TestCase("album", "dest/album", "dest/album/c.txt", "c")]
    public async Task Move_IntoAnEmptyFolderLeftOnTheDisk_Works_AndTheFolderIsIndexed(string source, string dest,
        string file, string content)
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");

        var moved = await _services.Commands.MoveAsync(Org, "src", source, dest);

        moved.Path.ShouldBe(dest);
        File.ReadAllText(Local(_source, file)).ShouldBe(content);
        _source.EntryExists(file).ShouldBeTrue();
        _source.EntryExists(source).ShouldBeFalse();
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, "dest/sub");
    }

    [TestCase("a.txt", "dest/a.txt", "dest/a.txt", "a")]
    [TestCase("album", "dest/album", "dest/album/c.txt", "c")]
    public async Task Copy_IntoAnEmptyFolderLeftOnTheDisk_Works_AndTheFolderIsIndexed(string source, string dest,
        string file, string content)
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");

        var copied = await _services.Transfers.CopyAsync(Org, "src", source, dest);

        copied.Path.ShouldBe(dest);
        File.ReadAllText(Local(_source, file)).ShouldBe(content);
        _source.EntryExists(file).ShouldBeTrue();
        _source.EntryExists(source).ShouldBeTrue();
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_source, "dest/sub");
    }

    [Test]
    public async Task Transfer_IntoAnEmptyFolderLeftInTheDestination_Works_AndTheFolderIsIndexed()
    {
        LeaveOnTheDisk(_destination, "dest", "dest/sub");

        await _services.Transfers.TransferAsync(Org, "src", "a.txt", Org, "dst", "dest/a.txt", keepSource: true);

        File.ReadAllText(Local(_destination, "dest/a.txt")).ShouldBe("a");
        IndexedType(_destination, "dest").ShouldBe(EntryType.Directory);
        ShouldStillBeOnTheDisk(_destination, "dest/sub");
    }

    [Test]
    public async Task Extraction_IntoAnEmptyFolderLeftOnTheDisk_Works_AndTheFolderIsIndexed()
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");
        using (var zip = ZipFile.Open(Local(_source, "flight.zip"), ZipArchiveMode.Create))
            foreach (var name in new[] { "x.txt", "inner/y.txt" })
                using (var entry = new StreamWriter(zip.CreateEntry(name).Open()))
                    entry.Write(name);
        _source.AddRaw("flight.zip");
        var request = new HeavyToolRequest("archive-extract", "1", Org, "src", null,
            JsonSerializer.SerializeToElement(new { sourcePath = "flight.zip", destPath = "dest" }));
        var tool = ExtractTool();

        await tool.ValidateAsync(request, ValidationContext(), CancellationToken.None);
        ShouldStillBeOnTheDisk(_source, "dest/sub");
        await tool.ExecuteAsync(request, ExecutionContext(), new Progress<HeavyToolProgress>(), CancellationToken.None);

        File.ReadAllText(Local(_source, "dest/x.txt")).ShouldBe("x.txt");
        File.ReadAllText(Local(_source, "dest/inner/y.txt")).ShouldBe("inner/y.txt");
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);
        _source.EntryExists("dest/inner/y.txt").ShouldBeTrue();
        ShouldStillBeOnTheDisk(_source, "dest/sub");
    }

    private static ArchiveExtractTool ExtractTool()
    {
        var settings = Microsoft.Extensions.Options.Options.Create(new AppSettings());
        return new ArchiveExtractTool(TestArchives.Extractor(new SharpCompressArchiveExtractor()),
            TestSettings.Options<ImportSettings>(settings), TestSettings.Options<ProcessingPlatformSettings>(settings),
            TestPaths.Policy, TestHeadroom.Default, TestJobs.FileIndexer(), new Registry.Adapters.FileSystem());
    }

    private IHeavyToolValidationContext ValidationContext()
    {
        var ctx = new Mock<IHeavyToolValidationContext>();
        ctx.SetupGet(c => c.Ddb).Returns(_source);
        ctx.SetupGet(c => c.Caller).Returns(new ClaimsPrincipal(new ClaimsIdentity()));
        return ctx.Object;
    }

    private IHeavyToolExecutionContext ExecutionContext()
    {
        var ctx = new Mock<IHeavyToolExecutionContext>();
        ctx.SetupGet(c => c.Ddb).Returns(_source);
        ctx.SetupGet(c => c.Storage).Returns(UnlimitedStorageQuota.Instance);
        ctx.SetupGet(c => c.TaskId).Returns("task-1");
        ctx.SetupGet(c => c.Dataset).Returns(new DatasetKey(Org, Guid.NewGuid()));
        ctx.SetupGet(c => c.WriteRecord).Returns(new FakeTaskWriteRecorder());
        ctx.SetupGet(c => c.BuildQueue).Returns(TestJobs.Scheduler(artifacts: TestPorts.Artifacts(_wrapper)));
        return ctx.Object;
    }

    // At the name itself, anything but a new folder is refused: a file, a move, a copy and a transfer would need the
    // directory removed first

    private static async Task RefusedAsync(DDB ddb, Func<Task> request, string held = "dest")
    {
        var before = State(ddb);

        var refusal = await Should.ThrowAsync<NameClashException>(request);

        refusal.ConflictPath.ShouldBe(held);
        refusal.StatusCode.ShouldBe(409);
        State(ddb).ShouldBe(before);
    }

    private static TestCaseData Request(string name, Func<EmptyFolderLeftOnDiskNativeTests, Task> request) =>
        new TestCaseData(request).SetArgDisplayNames(name);

    private Task<EntryDto> NewFolder() => _services.Commands.CreateFolderAsync(Org, "src", "dest");
    private Task<EntryDto> Upload() => _services.Manager.AddNew(Org, "src", "dest", Content("uploaded"));
    private Task<EntryDto> MoveFile() => _services.Commands.MoveAsync(Org, "src", "a.txt", "dest");
    private Task<EntryDto> MoveFolder() => _services.Commands.MoveAsync(Org, "src", "album", "dest");
    private Task<EntryDto> CopyFile() => _services.Transfers.CopyAsync(Org, "src", "a.txt", "dest");
    private Task<EntryDto> CopyFolder() => _services.Transfers.CopyAsync(Org, "src", "album", "dest");

    // The requests that place something other than a new folder at the name
    private static IEnumerable<TestCaseData> RequestsThatPlaceAnEntry() =>
    [
        Request("upload", t => t.Upload()), Request("move of a file", t => t.MoveFile()),
        Request("move of a folder", t => t.MoveFolder()), Request("copy of a file", t => t.CopyFile()),
        Request("copy of a folder", t => t.CopyFolder())
    ];

    [TestCaseSource(nameof(RequestsThatPlaceAnEntry))]
    public Task AnEmptyFolderLeftOnTheDisk_HoldsTheName_ForAnythingButANewFolder(
        Func<EmptyFolderLeftOnDiskNativeTests, Task> request)
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub");

        return RefusedAsync(_source, () => request(this));
    }

    [Test]
    public Task AnEmptyFolderLeftInTheDestination_HoldsTheName_ForATransfer([Values] bool keepSource)
    {
        LeaveOnTheDisk(_destination, "dest", "dest/sub");

        return RefusedAsync(_destination, () =>
            _services.Transfers.TransferAsync(Org, "src", "a.txt", Org, "dst", "dest", keepSource: keepSource));
    }

    // Every other name that is held stays held, for a new folder too

    private static IEnumerable<TestCaseData> RequestsThatNeverReplace() =>
    [
        Request("new folder", t => t.NewFolder()), Request("move of a file", t => t.MoveFile()),
        Request("copy of a file", t => t.CopyFile())
    ];

    private static IEnumerable<TestCaseData> AllRequests() =>
        [.. RequestsThatNeverReplace(), Request("upload", t => t.Upload())];

    [TestCaseSource(nameof(AllRequests))]
    public Task AFolderLeftOnTheDiskThatHoldsAFile_StillHoldsTheName(Func<EmptyFolderLeftOnDiskNativeTests, Task> request)
    {
        LeaveOnTheDisk(_source, "dest", "dest/sub", "dest/empty");
        File.WriteAllText(Local(_source, "dest/sub/kept.txt"), "kept");

        return RefusedAsync(_source, () => request(this));
    }

    [TestCaseSource(nameof(RequestsThatNeverReplace))]
    public Task AFileThatTheIndexDoesNotList_StillHoldsTheName(Func<EmptyFolderLeftOnDiskNativeTests, Task> request)
    {
        File.WriteAllText(Local(_source, "dest"), "loose");

        return RefusedAsync(_source, () => request(this));
    }

    [TestCaseSource(nameof(AllRequests))]
    public Task AFolderLeftOnTheDiskThatHoldsALink_StillHoldsTheName(Func<EmptyFolderLeftOnDiskNativeTests, Task> request)
    {
        LeaveOnTheDisk(_source, "dest");
        SymbolicLinks.CreateFile(Local(_source, "dest/link"), Local(_source, "a.txt"));

        return RefusedAsync(_source, () => request(this));
    }

    [Test]
    public async Task AnIndexedEmptyFolder_StillHoldsTheName_ForANewFolder()
    {
        Directory.CreateDirectory(Local(_source, "dest"));
        _source.AddRaw("dest");
        IndexedType(_source, "dest").ShouldBe(EntryType.Directory);

        await RefusedAsync(_source, NewFolder);
        await RefusedAsync(_source, Upload);
    }

    // An indexed empty folder with an accented name, asked in another letter case: held by the index, and its
    // directory stays (the lookup of the index folds Unicode letter case in this libddb; the unit tests of the lookup
    // cover an index that folds ASCII letters only, as older libddb did)
    [TestCase("\u00e9t\u00e9", "\u00c9t\u00e9")]
    public async Task AnIndexedEmptyFolderWithAnAccentedName_HoldsItsNameInAnotherLetterCase(string indexed, string asked)
    {
        Directory.CreateDirectory(Local(_source, indexed));
        _source.AddRaw(indexed);
        var before = State(_source);

        var refusal = await Should.ThrowAsync<NameClashException>(() =>
            _services.Commands.CreateFolderAsync(Org, "src", asked));

        refusal.ConflictPath.ShouldBe(indexed);
        State(_source).ShouldBe(before);
        ShouldStillBeOnTheDisk(_source, indexed);
        _source.EntryExists(asked).ShouldBeFalse();
    }

    [Test]
    public async Task TheUploadsFolderInAnotherLetterCase_IsRefused_AndTheUploadsFolderStays()
    {
        var uploads = Local(_source, IDDB.UploadsFolderName);
        Directory.CreateDirectory(uploads);
        Directory.EnumerateFileSystemEntries(uploads).ShouldBeEmpty();

        var refusal = await Should.ThrowAsync<NameClashException>(() =>
            _services.Commands.CreateFolderAsync(Org, "src", ".Uploads"));

        refusal.ConflictPath.ShouldBe(IDDB.UploadsFolderName);
        Directory.Exists(uploads).ShouldBeTrue();
        _source.FindSummaries(EntryQuery.All).Select(e => e.Path)
            .ShouldNotContain(p => p.StartsWith('.'));
    }

    [Test]
    public async Task AnEmptyFolderBehindALinkOutOfTheDataset_IsRefused_AndStays()
    {
        var outside = _root + "-outside";
        Directory.CreateDirectory(Path.Combine(outside, "e"));
        var link = Local(_source, "ln");
        try
        {
            SymbolicLinks.CreateFolder(link, outside);
            var refusal = await Should.ThrowAsync<NameClashException>(() =>
                _services.Commands.CreateFolderAsync(Org, "src", "ln/e"));

            refusal.ConflictPath.ShouldBe("ln/e");
            Directory.Exists(Path.Combine(outside, "e")).ShouldBeTrue();
            _source.EntryExists("ln").ShouldBeFalse();
        }
        finally
        {
            File.Delete(link);
            Directory.Delete(outside, true);
        }
    }

    // A check that only reads: the masked copy of a raster is "there" (a folder holds its name), and nothing changes
    [Test]
    public async Task TheCheckForAMaskedCopy_FindsAnEmptyFolderLeftOnTheDisk_AndLeavesIt()
    {
        LeaveOnTheDisk(_source, "ortho_masked.tif", "ortho_masked.tif/sub");

        var check = await _services.Processing.CheckMaskedFileExistsAsync(Org, "src", "ortho.tif");

        check.Exists.ShouldBeTrue();
        check.OutputPath.ShouldBe("ortho_masked.tif");
        ShouldStillBeOnTheDisk(_source, "ortho_masked.tif/sub");
    }
}
