using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Registry.Adapters;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Services.Adapters;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The whole-dataset archive carries the index as one database file, with what was written to it, and no write-ahead
/// log or shared-memory file beside it, so the unzipped folder opens as it is: the index of the archive is a copy that
/// folded the log in, never the live file and its log copied at two moments. An index written while it is copied is
/// not archived torn: the archive fails as the index being busy.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ZipArchiveBuilderTests"
/// </summary>
[TestFixture]
public class ZipArchiveBuilderTests
{
    private string _root = null!;
    private string _index = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "zipbuilder-" + Guid.NewGuid().ToString("N"));
        var ddbFolder = Path.Combine(_root, IDDB.DatabaseFolderName);
        Directory.CreateDirectory(Path.Combine(ddbFolder, Registry.Adapters.DroneDB.DDB.BuildFolderName, "hash"));
        Directory.CreateDirectory(Path.Combine(ddbFolder, "zz-after-build"));
        File.WriteAllText(Path.Combine(ddbFolder, Registry.Adapters.DroneDB.DDB.BuildFolderName, "hash", "cog.tif"), "built");
        File.WriteAllText(Path.Combine(ddbFolder, "zz-after-build", "meta.json"), "{}");
        _index = Path.Combine(ddbFolder, IDDB.DatabaseFileName);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private Mock<IDDB> Dataset(bool checkpointed)
    {
        var ddb = new Mock<IDDB>();
        ddb.SetupGet(d => d.DatasetFolderPath).Returns(_root);
        ddb.SetupGet(d => d.DerivedFolderPaths)
            .Returns([Path.Combine(_root, IDDB.DatabaseFolderName, Registry.Adapters.DroneDB.DDB.BuildFolderName)]);
        ddb.Setup(d => d.Checkpoint()).Returns(checkpointed);
        return ddb;
    }

    private static async Task<ZipArchive> ArchiveAsync(ZipArchiveBuilder builder, IDDB ddb)
    {
        var output = new MemoryStream();
        await builder.WriteZipAsync(ddb, [], [], includeDdb: true, output);
        output.Position = 0;
        return new ZipArchive(output, ZipArchiveMode.Read);
    }

    [Test]
    public async Task WholeDataset_ArchivesTheIndexAsOneDatabase_WithTheWritesStillInItsLog()
    {
        // The index in log mode, with writes no checkpoint moved into the database file: another connection keeps it
        // open, and the checkpoint before the archive could not complete
        TestIndexFiles.Write(_index);
        using var live = TestIndexFiles.Open(_index);
        using (var mode = live.CreateCommand())
        {
            mode.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            mode.ExecuteNonQuery();
        }

        foreach (var path in new[] { "a.txt", "folder/b.txt" })
        {
            using var insert = live.CreateCommand();
            insert.CommandText = "INSERT INTO entries (path) VALUES ($path)";
            insert.Parameters.AddWithValue("$path", path);
            insert.ExecuteNonQuery();
        }

        new FileInfo(_index + "-wal").Length.ShouldBeGreaterThan(0, "the writes are in the log only");
        var ddb = Dataset(checkpointed: false);

        using var archive = await ArchiveAsync(TestScratch.ZipBuilder(), ddb.Object);

        var names = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
        ddb.Verify(d => d.Checkpoint(), Times.Once);
        names.ShouldContain(".ddb/" + IDDB.DatabaseFileName);
        names.ShouldNotContain(".ddb/" + IDDB.DatabaseFileName + "-wal");
        names.ShouldNotContain(".ddb/" + IDDB.DatabaseFileName + "-shm");
        names.ShouldContain(".ddb/zz-after-build/meta.json"); // an exclusion does not stop the walk
        names.ShouldNotContain(n => n.Contains("/" + Registry.Adapters.DroneDB.DDB.BuildFolderName + "/"));

        // The unzipped index opens by itself, out of log mode, with every write
        var unzipped = Path.Combine(_root, "unzipped", IDDB.DatabaseFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(unzipped)!);
        archive.GetEntry(".ddb/" + IDDB.DatabaseFileName)!.ExtractToFile(unzipped);
        TestIndexFiles.Entries(unzipped).ShouldBe(["a.txt", "folder/b.txt"]);
        using (var opened = TestIndexFiles.Open(unzipped))
        using (var mode = opened.CreateCommand())
        {
            mode.CommandText = "PRAGMA journal_mode";
            ((string)mode.ExecuteScalar()!).ShouldBe("delete");
        }

        // No scratch copy is left in the dataset, and the live index still has its log
        Directory.EnumerateFiles(Path.Combine(_root, IDDB.UploadsFolderName)).ShouldBeEmpty();
        File.Exists(_index + "-wal").ShouldBeTrue();
    }

    [Test]
    public async Task AnIndexWrittenWhileItIsCopied_FailsTheArchiveAsBusy_AndLeavesNoCopy()
    {
        TestIndexFiles.Write(_index, "a.txt");

        // A checkpoint of another connection writes the database file while it is copied
        var real = new FileSystem();
        var fs = new Mock<IFileSystem>();
        fs.Setup(f => f.Exists(It.IsAny<string>())).Returns((string p) => real.Exists(p));
        fs.Setup(f => f.GetFileSize(It.IsAny<string>())).Returns((string p) => real.GetFileSize(p));
        fs.Setup(f => f.GetLastWriteTime(It.IsAny<string>())).Returns((string p) => real.GetLastWriteTime(p));
        fs.Setup(f => f.Delete(It.IsAny<string>())).Callback((string p) => real.Delete(p));
        fs.Setup(f => f.Copy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback((string source, string destination, bool overwrite) =>
            {
                real.Copy(source, destination, overwrite);
                if (source == _index)
                    File.AppendAllText(_index, new string('x', 4096));
            });
        var builder = new ZipArchiveBuilder(new DatasetIndexCopier(TestScratch.Provider, fs.Object));

        await Should.ThrowAsync<DdbBusyException>(() => ArchiveAsync(builder, Dataset(checkpointed: true).Object));

        Directory.EnumerateFiles(Path.Combine(_root, IDDB.UploadsFolderName)).ShouldBeEmpty();
    }
}
