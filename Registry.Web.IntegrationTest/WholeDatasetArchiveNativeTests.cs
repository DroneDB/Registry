using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: the archive of a whole dataset, unzipped, is a dataset that libddb opens as it is, with the
/// entries of the dataset. Its index is one database file, with no write-ahead log or shared-memory file beside it.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~WholeDatasetArchiveNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class WholeDatasetArchiveNativeTests
{
    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private DDB _ddb = null!;
    private string _unzipped = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "wholearchive-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(_root, "dataset");
        Directory.CreateDirectory(folder);
        _ddb = new DDB(folder, _wrapper);
        _ddb.Init();
        _unzipped = Path.Combine(_root, "unzipped");
    }

    [TearDown]
    public void TearDown()
    {
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        _wrapper.ReleaseConnections(_unzipped);
        Directory.Delete(_root, true);
    }

    private void Add(string path, string content)
    {
        var local = Path.Combine(_ddb.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        _ddb.AddRaw(path);
    }

    [Test]
    public async Task TheUnzippedArchive_IsADatasetWithTheSameEntries_AndAnIndexWithoutLog()
    {
        Add("a.txt", "a");
        Add("folder/b.txt", "b");
        Add("folder/deeper/c.txt", "c");
        var builder = TestScratch.ZipBuilder();
        var (files, folders, includeDdb) = builder.ExpandPaths(_ddb, null);

        await using (var output = File.Create(Path.Combine(_root, "dataset.zip")))
            await builder.WriteZipAsync(_ddb, files, folders, includeDdb, output);

        using (var archive = ZipFile.OpenRead(Path.Combine(_root, "dataset.zip")))
        {
            var names = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
            names.ShouldContain(IDDB.DatabaseFolderName + "/" + IDDB.DatabaseFileName);
            names.ShouldNotContain(n => n.EndsWith(IDDB.DatabaseFileName + "-wal", StringComparison.Ordinal));
            names.ShouldNotContain(n => n.EndsWith(IDDB.DatabaseFileName + "-shm", StringComparison.Ordinal));
        }

        await ZipFile.ExtractToDirectoryAsync(Path.Combine(_root, "dataset.zip"), _unzipped);
        var unzipped = new DDB(_unzipped, _wrapper);

        static string[] Paths(DDB ddb) =>
            ddb.FindSummaries(EntryQuery.All).Select(e => e.Path).Order(StringComparer.Ordinal).ToArray();

        Paths(unzipped).ShouldBe(Paths(_ddb));
        Paths(unzipped).ShouldContain("folder/deeper/c.txt");
    }
}
