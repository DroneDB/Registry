using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Adapters;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A folder made with New folder is in the index and nowhere on the disk: moving or renaming it (<c>PUT …/obj</c>,
/// what drag and drop and the rename dialog call) keeps it in the index under its new path instead of failing on the
/// disk. A move that fails half way leaves the index and the disk as they were, whichever of the two fails: the files
/// move first, and go back when the index refuses.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~EmptyFolderMoveHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EmptyFolderMoveHttpTests : IDisposable
{
    private const string Owner = "emptymove-owner";
    private const string Org = "emptymove-org";
    private const string Ds = "emptymove-ds";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private FaultyFileSystem _fs = null!;
    private string _folder = null!;
    private readonly Dictionary<string, EntryType> _index = [];
    private readonly List<string> _moves = [];
    private readonly LogCapture _logs = new();
    private bool _indexRefusesMove;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _fs = new FaultyFileSystem();
        _factory = new RegistryWebFactory(
            new Dictionary<string, string> { ["Serilog:LevelSwitches:$controlSwitch"] = "Information" },
            services =>
            {
                services.RemoveAll<IFileSystem>();
                services.AddSingleton<IFileSystem>(_fs);
                services.AddSingleton<ILogEventSink>(_logs);
            });
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        // The index of the dataset: a path to its type
        _factory.DdbWrapper.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string path) => _index.TryGetValue(path, out var type)
                ? new Entry { Path = path, Type = type, Hash = "h", Size = 3, ModifiedTime = DateTime.UtcNow }
                : null);
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.Is<EntryQuery>(q => !q.Recursive)))
            .Returns((string _, EntryQuery q) => _index
                .Where(e => string.Equals(Parent(e.Key), q.Path ?? string.Empty, StringComparison.Ordinal))
                .Select(e => new EntrySummary { Path = e.Key, Hash = "h", Type = e.Value }).ToList());
        // The move of the index: everything below the folder follows it, or the index refuses
        _factory.DdbWrapper.Setup(d => d.MoveEntry(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string _, string source, string dest) =>
            {
                if (_indexRefusesMove)
                    throw new DdbException("The index is damaged");

                _moves.Add($"{source}>{dest}");
                foreach (var path in _index.Keys.Where(p => p == source || p.StartsWith(source + "/", StringComparison.Ordinal)).ToArray())
                {
                    var type = _index[path];
                    _index.Remove(path);
                    _index[dest + path[source.Length..]] = type;
                }
            });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        var ds = Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();

        _folder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef).DatasetFolderPath;
    }

    [SetUp]
    public void SetUp()
    {
        _index.Clear();
        _moves.Clear();
        _logs.Clear();
        _indexRefusesMove = false;
        _fs.FolderMoveFailure = null;
        _fs.FolderMoveFailureAfter = 0;
        _fs.FolderMoves = 0;
        Directory.CreateDirectory(_folder);
        foreach (var entry in Directory.EnumerateFileSystemEntries(_folder))
        {
            if (Directory.Exists(entry))
                Directory.Delete(entry, true);
            else
                System.IO.File.Delete(entry);
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task Rename_OfAnEmptyFolder_StaysInTheIndexUnderTheNewPath()
    {
        IndexOnlyFolder("drafts");

        var (status, body) = await PutAsync("drafts", "final");

        status.ShouldBe(HttpStatusCode.OK);
        body["path"]!.GetValue<string>().ShouldBe("final");
        _moves.ShouldBe(["drafts>final"]);
        _index.ShouldContainKey("final");
        _index.ShouldNotContainKey("drafts");
        OnDisk("final").ShouldBeFalse("the move put a folder on the disk that the index alone had");
    }

    [Test]
    public async Task Move_OfAnEmptyFolderIntoAnotherEmptyFolder_StaysInTheIndex()
    {
        IndexOnlyFolder("drafts");
        IndexOnlyFolder("archive");

        var (status, body) = await PutAsync("drafts", "archive/drafts");

        status.ShouldBe(HttpStatusCode.OK);
        body["path"]!.GetValue<string>().ShouldBe("archive/drafts");
        _index.ShouldContainKey("archive/drafts");
        OnDisk("archive").ShouldBeFalse();
    }

    // The folder is empty on the disk too (made earlier, or a nested one whose parent was created): it moves as ever
    [Test]
    public async Task Move_OfAFolderWithFiles_MovesTheFilesAsBefore()
    {
        File("album/a.txt", "a");
        File("album/sub/b.txt", "b");

        var (status, _) = await PutAsync("album", "photos");

        status.ShouldBe(HttpStatusCode.OK);
        Read("photos/a.txt").ShouldBe("a");
        Read("photos/sub/b.txt").ShouldBe("b");
        OnDisk("album").ShouldBeFalse();
    }

    [Test]
    public async Task Move_OfAnEmptyFolderOntoAnExistingName_Is409_AndChangesNothing()
    {
        IndexOnlyFolder("drafts");
        File("taken.txt", "taken");

        var (status, body) = await PutAsync("drafts", "taken.txt");

        status.ShouldBe(HttpStatusCode.Conflict);
        body["conflictPath"]!.GetValue<string>().ShouldBe("taken.txt");
        _moves.ShouldBeEmpty();
        _index.ShouldContainKey("drafts");
        Read("taken.txt").ShouldBe("taken");
    }

    // A file cannot hold anything: a destination below one is refused before the disk or the index is touched, with
    // the reason, and is not a server fault (the disk refused to create the folder below the file: 500)
    [TestCase("b.txt/x/a.txt")]
    [TestCase("b.txt/a.txt")]
    public async Task Move_BelowAFile_Is409WithTheReason_AndChangesNothing(string dest)
    {
        File("a.txt", "a");
        File("b.txt", "b");

        var (status, body) = await PutAsync("a.txt", dest);

        status.ShouldBe(HttpStatusCode.Conflict);
        body["detail"]!.GetValue<string>().ShouldBe($"Cannot place '{dest}': 'b.txt' is a file, not a folder");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        body.ContainsKey("conflictPath").ShouldBeFalse("no replace makes the path possible");
        _moves.ShouldBeEmpty();
        _index.Keys.ShouldBe(["a.txt", "b.txt"], ignoreOrder: true);
        Read("a.txt").ShouldBe("a");
        Read("b.txt").ShouldBe("b");
        Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName).Where(n => n != ".ddb")
            .ShouldBe(["a.txt", "b.txt"], ignoreOrder: true);
        // The request's own (the host logs its startup work meanwhile)
        _logs.AtLeast(LogLevel.Error)
            .Where(r => (r.Message + r.Exception).Contains("b.txt", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    // The files move first: when the move of the disk fails the index was never asked to change
    [Test]
    public async Task Move_WhenTheDiskMoveFails_LeavesTheIndexAndTheDiskAsTheyWere()
    {
        File("album/a.txt", "a");
        _fs.FolderMoveFailure = new IOException("The disk failed");

        var (status, _) = await PutAsync("album", "photos");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        _fs.FolderMoves.ShouldBe(1);
        _moves.ShouldBeEmpty();
        _index.Keys.ShouldBe(["album", "album/a.txt"], ignoreOrder: true);
        Read("album/a.txt").ShouldBe("a");
        OnDisk("photos").ShouldBeFalse();
    }

    // The index refuses after the files moved: they go back, so the folder is where the index still says it is
    [TestCase(true)]
    [TestCase(false)]
    public async Task Move_WhenTheIndexRefusesAfterTheFilesMoved_PutsThemBack(bool isFolder)
    {
        string source, dest;
        if (isFolder)
        {
            File("album/a.txt", "a");
            (source, dest) = ("album", "photos");
        }
        else
        {
            File("a.txt", "a");
            (source, dest) = ("a.txt", "b.txt");
        }

        _indexRefusesMove = true;

        var (status, _) = await PutAsync(source, dest);

        status.ShouldBe(HttpStatusCode.InternalServerError);
        _moves.ShouldBeEmpty();
        _index.ShouldContainKey(source);
        _index.ShouldNotContainKey(dest);
        Read(isFolder ? "album/a.txt" : "a.txt").ShouldBe("a");
        OnDisk(dest).ShouldBeFalse("the files were left at the destination");
    }

    // The folders the move made above the destination go with the files that go back, and a folder that was on the
    // disk before stays
    [TestCase(true)]
    [TestCase(false)]
    public async Task Move_WhenTheIndexRefuses_RemovesTheFoldersItCreatedAboveTheDestination(bool isFolder)
    {
        string source;
        if (isFolder)
        {
            File("album/a.txt", "a");
            source = "album";
        }
        else
        {
            File("a.txt", "a");
            source = "a.txt";
        }

        Directory.CreateDirectory(Path.Combine(_folder, "kept"));
        _indexRefusesMove = true;

        var (status, _) = await PutAsync(source, $"kept/new1/new2/{source}");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        Read(isFolder ? "album/a.txt" : "a.txt").ShouldBe("a");
        OnDisk("kept/new1").ShouldBeFalse("the folders the failed move created were left on the disk");
        OnDisk("kept").ShouldBeTrue("a folder that was on the disk before the move is not the move's to remove");
    }

    // A disk move that fails leaves no folder it made for the destination either
    [Test]
    public async Task Move_WhenTheDiskMoveFails_RemovesTheFoldersItCreatedAboveTheDestination()
    {
        File("album/a.txt", "a");
        _fs.FolderMoveFailure = new IOException("The disk failed");

        var (status, _) = await PutAsync("album", "new1/new2/album");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        Read("album/a.txt").ShouldBe("a");
        OnDisk("new1").ShouldBeFalse("the folders the failed move created were left on the disk");
    }

    // What cannot be put back is logged and never hides why the move failed
    [Test]
    public async Task Move_WhenTheIndexRefusesAndTheFilesCannotGoBack_AnswersTheFailureOfTheIndex()
    {
        File("album/a.txt", "a");
        _indexRefusesMove = true;
        _fs.FolderMoveFailureAfter = 1;
        _fs.FolderMoveFailure = new IOException("The disk failed again");

        var (status, body) = await PutAsync("album", "photos");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        body["detail"]!.GetValue<string>().ShouldNotContain("The disk failed again");
        _fs.FolderMoves.ShouldBe(2);
        _index.ShouldContainKey("album");
    }

    // An index-only folder was never on the disk, so a refusal of the index has nothing to put back
    [Test]
    public async Task Move_OfAnEmptyFolder_WhenTheIndexRefuses_TouchesNoFile()
    {
        IndexOnlyFolder("drafts");
        _indexRefusesMove = true;

        var (status, _) = await PutAsync("drafts", "final");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        _fs.FolderMoves.ShouldBe(0);
        _index.ShouldContainKey("drafts");
        _index.ShouldNotContainKey("final");
    }

    // A folder as New folder makes it: in the index, nothing on the disk
    private void IndexOnlyFolder(string path) => _index[path] = EntryType.Directory;

    // A file the index lists and the disk holds, with the folders above it
    private void File(string path, string text)
    {
        var local = Path.Combine(_folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        System.IO.File.WriteAllText(local, text);
        _index[path] = EntryType.Generic;
        for (var folder = Parent(path); folder.Length > 0; folder = Parent(folder))
            _index[folder] = EntryType.Directory;
    }

    private bool OnDisk(string path) => Directory.Exists(Path.Combine(_folder, path)) || System.IO.File.Exists(Path.Combine(_folder, path));

    private string Read(string path) => System.IO.File.ReadAllText(Path.Combine(_folder, path));

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private async Task<(HttpStatusCode Status, JsonObject Body)> PutAsync(string source, string dest)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["source"] = source, ["dest"] = dest });
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/orgs/{Org}/ds/{Ds}/obj") { Content = content }.AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    // The real file system, whose folder move can be made to fail (from the move number FolderMoveFailureAfter + 1)
    private sealed class FaultyFileSystem : FileSystem, IFileSystem
    {
        public Exception? FolderMoveFailure { get; set; }
        public int FolderMoveFailureAfter { get; set; }
        public int FolderMoves { get; set; }

        public new void FolderMove(string sourceFolder, string destFolder)
        {
            FolderMoves++;
            if (FolderMoveFailure != null && FolderMoves > FolderMoveFailureAfter)
                throw FolderMoveFailure;
            base.FolderMove(sourceFolder, destFolder);
        }
    }
}
