using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Exceptions;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The one "does this name already exist" lookup of what the Registry writes into a dataset
/// (<see cref="DatasetEntryLookup"/>, D-040): names match without regard to letter case, an unindexed file on disk
/// counts, and a refusal is a <see cref="NameClashException"/> whose 409 body carries the clash message of
/// <see cref="InputRules.NameClashMessage"/> and the <c>conflictPath</c> member.
/// </summary>
[TestFixture]
public class DatasetEntryLookupTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "entry-lookup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    // A dataset whose index lists the given entries (folders end with '/'), each on disk as in a real dataset
    private Mock<IDDB> Dataset(params string[] entries)
    {
        var all = entries.Select(e => new EntrySummary
        {
            Path = e.TrimEnd('/'),
            Type = e.EndsWith('/') ? EntryType.Directory : EntryType.GeoRaster
        }).ToList();
        foreach (var e in all)
        {
            var local = Path.Combine(_folder, e.Path.Replace('/', Path.DirectorySeparatorChar));
            if (e.Type == EntryType.Directory)
                Directory.CreateDirectory(local);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                // A case-insensitive file system keeps one of two names that differ only in case
                if (!File.Exists(local)) File.WriteAllText(local, "x");
            }
        }

        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.EntryExists(It.IsAny<string>())).Returns<string>(p => all.Any(e => e.Path == p));
        ddb.Setup(d => d.GetEntry(It.IsAny<string>())).Returns<string>(p =>
            all.FirstOrDefault(e => e.Path == p) is { } e ? new Entry { Path = e.Path, Type = e.Type } : null);
        ddb.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>())).Returns<EntryQuery>(q =>
            all.Where(e => Parent(e.Path) == (q.Path ?? string.Empty)).ToList());
        ddb.Setup(d => d.GetLocalPath(It.IsAny<string>()))
            .Returns<string>(p => Path.Combine(_folder, p.Replace('/', Path.DirectorySeparatorChar)));
        return ddb;
    }

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    [Test]
    public void FreeName_IsNotFound()
    {
        DatasetEntryLookup.FindExisting(Dataset("a.tif").Object, "b.tif").ShouldBeNull();
        DatasetEntryLookup.ResolveOutput(Dataset("a.tif").Object, "dir/b.tif", overwrite: false).ShouldBe("dir/b.tif");
    }

    [Test]
    public void ExactName_IsFound()
    {
        var found = DatasetEntryLookup.FindExisting(Dataset("dir/", "dir/a.tif").Object, "dir/a.tif");

        found.ShouldBe(new ExistingEntry("dir/a.tif", false));
    }

    [Test]
    public void NameInAnotherLetterCase_IsFound_WithItsOwnPath()
    {
        var found = DatasetEntryLookup.FindExisting(Dataset("Images/", "Images/IMG_1.TIF").Object, "images/img_1.tif");

        found.ShouldBe(new ExistingEntry("Images/IMG_1.TIF", false));
    }

    [Test]
    public void ExactMatch_WinsOverACaseVariant()
    {
        var found = DatasetEntryLookup.FindExisting(Dataset("A.tif", "a.tif").Object, "a.tif");

        found!.Path.ShouldBe("a.tif");
    }

    [Test]
    public void Folder_IsFoundAsAFolder()
    {
        DatasetEntryLookup.FindExisting(Dataset("Photos/").Object, "photos")
            .ShouldBe(new ExistingEntry("Photos", true));
    }

    // FR-UPL-03: every upload asks twice; a large folder must not be listed for each file
    [Test]
    public void TheLookup_AsksTheIndexByName_AndFindsANameInAnotherCase()
    {
        var ddb = Dataset("Big/", "Big/IMG_1.TIF", "Big/IMG_2.TIF");

        DatasetEntryLookup.ResolveOutput(ddb.Object, "big/new.tif", overwrite: false).ShouldBe("Big/new.tif");
        DatasetEntryLookup.FindExisting(ddb.Object, "big/img_2.tif").ShouldBe(new ExistingEntry("Big/IMG_2.TIF", false));

        // Every index query asks for one name, never for the whole folder
        ddb.Verify(d => d.FindSummaries(It.Is<EntryQuery>(q => string.IsNullOrEmpty(q.NamePattern) || q.Recursive)), Times.Never);
        ddb.Verify(d => d.FindSummaries(It.IsAny<EntryQuery>()), Times.AtLeastOnce);
        ddb.Verify(d => d.Find(It.IsAny<EntryQuery>()), Times.Never);
    }

    [Test]
    public void AnIndexedEntryInAnotherCase_IsFound_AlsoWithoutItsFileOnDisk()
    {
        var ddb = Dataset("Out/", "Out/Merged.tif");
        File.Delete(Path.Combine(_folder, "Out", "Merged.tif"));

        DatasetEntryLookup.FindExisting(ddb.Object, "out/merged.TIF").ShouldBe(new ExistingEntry("Out/Merged.tif", false));
    }

    [Test]
    public void ANameWithAWildcard_MatchesOnlyItself()
    {
        File.WriteAllText(Path.Combine(_folder, "ab.tif"), "x");

        DatasetEntryLookup.FindExisting(Dataset().Object, "a?.tif").ShouldBeNull();
        DatasetEntryLookup.FindExisting(Dataset().Object, "AB.TIF").ShouldBe(new ExistingEntry("ab.tif", false));
    }

    [Test]
    public void AFolderOnDiskThatTheIndexDoesNotList_IsAFolder()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "Loose"));

        DatasetEntryLookup.FindExisting(Dataset().Object, "loose").ShouldBe(new ExistingEntry("Loose", true));
        Directory.Exists(Path.Combine(_folder, "Loose")).ShouldBeTrue();
    }

    // What a delete of an earlier build left: the entries of a folder were removed, the directory stayed on the disk
    private string LeftOnTheDisk(params string[] folders)
    {
        foreach (var folder in folders)
            Directory.CreateDirectory(Local(folder));
        return Local(folders[0].Split('/')[0]);
    }

    private string Local(string path) => Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));

    // Every lookup that is not the creation of a folder, as its callers ask it: the name is held, by a folder
    private static IEnumerable<TestCaseData> LookupsThatDoNotCreateAFolder() =>
    [
        new TestCaseData((Action<IDDB>)(ddb => DatasetEntryLookup.FindExisting(ddb, "left")
            .ShouldBe(new ExistingEntry("Left", true)))).SetArgDisplayNames("find"),
        new TestCaseData((Action<IDDB>)(ddb => DatasetEntryLookup.Locate(ddb, "left")
            .ShouldBe(new EntryLocation("Left", new ExistingEntry("Left", true))))).SetArgDisplayNames("locate"),
        new TestCaseData((Action<IDDB>)(ddb => Should.Throw<NameClashException>(() =>
            DatasetEntryLookup.ResolveOutput(ddb, "left", overwrite: true)).ConflictPath.ShouldBe("Left")))
            .SetArgDisplayNames("output of a tool, an upload"),
        new TestCaseData((Action<IDDB>)(ddb => Should.Throw<NameClashException>(() =>
            DatasetEntryLookup.RequirePlaceable(ddb, "left")).ConflictPath.ShouldBe("Left")))
            .SetArgDisplayNames("copy, transfer"),
        new TestCaseData((Action<IDDB>)(ddb => new DatasetEntryLookup.Resolver(ddb).Locate("left").Existing
            .ShouldBe(new ExistingEntry("Left", true)))).SetArgDisplayNames("extraction and its estimate")
    ];

    [TestCaseSource(nameof(LookupsThatDoNotCreateAFolder))]
    public void AnEmptyFolderLeftOnTheDisk_HoldsTheName_ForAnythingButANewFolder_AndStaysOnTheDisk(Action<IDDB> lookup)
    {
        LeftOnTheDisk("Left/a/b", "Left/c");

        lookup(Dataset().Object);

        Directory.Exists(Local("Left/a/b")).ShouldBeTrue();
        Directory.Exists(Local("Left/c")).ShouldBeTrue();
    }

    [TestCase("Left")]
    [TestCase("Left", "Left/a/b", "Left/c", "Left/.hidden")]
    public void ANewFolder_TakesAnEmptyFolderLeftOnTheDisk_InItsLetterCase_AndChangesNothing(params string[] left)
    {
        LeftOnTheDisk(left);

        DatasetEntryLookup.LocateNewFolder(Dataset().Object, "left")
            .ShouldBe(new NewFolderLocation("Left", AdoptsFolderOnDisk: true));

        foreach (var folder in left)
            Directory.Exists(Local(folder)).ShouldBeTrue();
    }

    [Test]
    public void ANewFolder_AtAFreeName_IsCreatedThere()
    {
        DatasetEntryLookup.LocateNewFolder(Dataset("Out/").Object, "OUT/new")
            .ShouldBe(new NewFolderLocation("Out/new", AdoptsFolderOnDisk: false));
    }

    [Test]
    public void ANewFolder_BelowAnEmptyFolderLeftOnTheDisk_IsCreatedInIt()
    {
        LeftOnTheDisk("Left");

        DatasetEntryLookup.LocateNewFolder(Dataset().Object, "left/new")
            .ShouldBe(new NewFolderLocation("Left/new", AdoptsFolderOnDisk: false));
        Directory.Exists(Local("Left")).ShouldBeTrue();
    }

    private void RefusedForANewFolder(string name, string held)
    {
        Should.Throw<NameClashException>(() => DatasetEntryLookup.LocateNewFolder(Dataset().Object, name))
            .ConflictPath.ShouldBe(held);
    }

    [TestCase("left/a/b/kept.txt")]
    [TestCase("left/.kept")]
    public void AFolderLeftOnTheDiskWithAFileAnywhereInIt_HoldsTheName_AndNothingOfItChanges(string file)
    {
        LeftOnTheDisk("left/a/b", "left/empty");
        File.WriteAllText(Local(file), "kept");

        RefusedForANewFolder("left", "left");

        File.ReadAllText(Local(file)).ShouldBe("kept");
        Directory.Exists(Local("left/empty")).ShouldBeTrue();
    }

    // A folder of its own index is a dataset, not an empty folder
    [Test]
    public void AFolderLeftOnTheDiskWithAnIndexFolderInIt_HoldsTheName()
    {
        LeftOnTheDisk("left/.DDB");

        RefusedForANewFolder("left", "left");

        Directory.Exists(Local("left/.DDB")).ShouldBeTrue();
    }

    [Test]
    public void AnIndexedEmptyFolder_StillHoldsTheName()
    {
        var ddb = Dataset("out/").Object;

        Should.Throw<NameClashException>(() => DatasetEntryLookup.ResolveOutput(ddb, "out", overwrite: false))
            .ConflictPath.ShouldBe("out");
        Should.Throw<NameClashException>(() => DatasetEntryLookup.LocateNewFolder(ddb, "OUT"))
            .ConflictPath.ShouldBe("out");
        Directory.Exists(Local("out")).ShouldBeTrue();
    }

    // An index whose name query folds ASCII letters only (libddb 1.12 and earlier) does not find the indexed "été" for
    // "Été"; the disk does. The folder is indexed at the spelling the disk has, so it is not one left on the disk
    [Test]
    public void AnIndexedEmptyFolderThatOnlyTheDiskFindsInAnotherLetterCase_StillHoldsTheName()
    {
        var ddb = Dataset("été/");
        ddb.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>())).Returns<EntryQuery>(q =>
            q.NamePattern is { } name && string.Equals(name, "été", StringComparison.Ordinal)
                ? [new EntrySummary { Path = name, Type = EntryType.Directory }]
                : []);

        Should.Throw<NameClashException>(() => DatasetEntryLookup.LocateNewFolder(ddb.Object, "Été"))
            .ConflictPath.ShouldBe("été");
        DatasetEntryLookup.Locate(ddb.Object, "Été").Existing
            .ShouldBe(new ExistingEntry("été", true));
        Directory.Exists(Local("été")).ShouldBeTrue();
    }

    [Test]
    public void AFileThatTheIndexDoesNotList_StillHoldsTheName()
    {
        File.WriteAllText(Local("loose"), "x");

        Should.Throw<NameClashException>(() =>
            DatasetEntryLookup.ResolveOutput(Dataset().Object, "loose", overwrite: false)).ConflictPath.ShouldBe("loose");
        RefusedForANewFolder("loose", "loose");
        Should.Throw<NameClashException>(() => DatasetEntryLookup.RequirePlaceable(Dataset().Object, "LOOSE"))
            .ConflictPath.ShouldBe("loose");
        File.ReadAllText(Local("loose")).ShouldBe("x");
    }

    [Test]
    public void ACopyOrATransfer_OverAnIndexedEntry_IsLeftToTheirOwnRule()
    {
        Should.NotThrow(() => DatasetEntryLookup.RequirePlaceable(Dataset("a.tif").Object, "a.tif"));
        Should.NotThrow(() => DatasetEntryLookup.RequirePlaceable(Dataset("Out/").Object, "out"));
    }

    // The staging folder of the uploads and the index folder are no folder of the dataset, whatever the letter case
    [TestCase(".uploads", ".Uploads", ".uploads")]
    [TestCase("a/.ddb", "a/.DDB", "a/.ddb")]
    public void AReservedFolderLeftOnTheDisk_HoldsTheName_InAnyLetterCase(string left, string name, string held)
    {
        LeftOnTheDisk(left);

        RefusedForANewFolder(name, held);

        Directory.Exists(Local(left)).ShouldBeTrue();
    }

    // A link is never followed and is never an empty folder: at the name, anywhere in the tree, or above the name
    [TestCase("link", "link")]
    [TestCase("left/link", "left")]
    [TestCase("link", "link/inside")]
    public void ALinkToAnEmptyFolder_HoldsTheName_AndNothingChanges(string link, string name)
    {
        var target = _folder + "-target";
        Directory.CreateDirectory(Path.Combine(target, "inside"));
        try
        {
            var local = Local(link);
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            SymbolicLinks.CreateFolder(local, target);

            RefusedForANewFolder(name, name);

            new DirectoryInfo(local).LinkTarget.ShouldBe(target);
            Directory.Exists(Path.Combine(target, "inside")).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(target, true);
        }
    }

    [Test]
    public void AnExtraction_WritesBelowAnEmptyFolderLeftOnTheDisk_InItsLetterCase()
    {
        LeftOnTheDisk("Left/a");
        var names = new DatasetEntryLookup.Resolver(Dataset().Object);

        names.Locate("LEFT/x.jpg").ShouldBe(new EntryLocation("Left/x.jpg", null));
        names.Locate("left/a").Existing.ShouldBe(new ExistingEntry("Left/a", true));
        Directory.Exists(Local("Left/a")).ShouldBeTrue();
    }

    [Test]
    public void FileOnDiskThatTheIndexDoesNotList_IsFound()
    {
        File.WriteAllText(Path.Combine(_folder, "loose.tif"), "x");

        DatasetEntryLookup.FindExisting(Dataset().Object, "loose.tif").ShouldBe(new ExistingEntry("loose.tif", false));
    }

    [Test]
    public void ExistingName_WithoutOverwrite_IsANameClash()
    {
        var ex = Should.Throw<NameClashException>(() =>
            DatasetEntryLookup.ResolveOutput(Dataset("out/", "out/Merged.tif").Object, "out/merged.tif", false));

        ex.ConflictPath.ShouldBe("out/Merged.tif");
        ex.Message.ShouldBe("A file or folder named 'Merged.tif' already exists in this folder");
        ex.Message.ShouldBe(InputRules.NameClashMessage("Merged.tif"));
        ex.StatusCode.ShouldBe(409);
        ex.NoRetry.ShouldBeTrue();
    }

    [Test]
    public void ExistingName_WithOverwrite_IsWrittenAtTheExistingPath()
    {
        DatasetEntryLookup.ResolveOutput(Dataset("out/", "out/Merged.tif").Object, "OUT/merged.TIF", true)
            .ShouldBe("out/Merged.tif");
    }

    [Test]
    public void FreeName_InAFolderOfAnotherLetterCase_IsPlacedInTheExistingFolder()
    {
        var ddb = Dataset("out/", "out/a.tif").Object;

        DatasetEntryLookup.ResolveOutput(ddb, "Out/new.tif", overwrite: false).ShouldBe("out/new.tif");
        DatasetEntryLookup.ResolveOutput(ddb, "OUT/sub/new.tif", overwrite: false).ShouldBe("out/sub/new.tif");
        DatasetEntryLookup.Locate(ddb, "Out/new.tif").Existing.ShouldBeNull();
        DatasetEntryLookup.ResolveOutput(ddb, "New/x.tif", overwrite: false).ShouldBe("New/x.tif");
    }

    [Test]
    public void AFolder_IsNeverReplacedByAFile()
    {
        Should.Throw<NameClashException>(() =>
            DatasetEntryLookup.ResolveOutput(Dataset("out/").Object, "out", true)).ConflictPath.ShouldBe("out");
    }

    [Test]
    public void ApiErrorResponder_WritesTheConflictPathMember()
    {
        var problems = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider()
            .GetRequiredService<ProblemDetailsFactory>();
        var http = new DefaultHttpContext();
        http.Request.Path = "/orgs/org/ds/ds/tasks";

        var (descriptor, problem) = new ApiErrorResponder(problems, new CapturingLogger<ApiErrorResponder>())
            .Describe(http, new NameClashException("out/Merged.tif"));

        descriptor.StatusCode.ShouldBe(409);
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(409);
        problem.Detail.ShouldBe("A file or folder named 'Merged.tif' already exists in this folder");
        problem.Extensions[ApiErrorResponder.ConflictPathMember].ShouldBe("out/Merged.tif");
        problem.Extensions[ApiErrorResponder.NoRetryMember].ShouldBe(true);
    }

    [Test]
    public void ApiErrorResponder_OtherConflicts_HaveNoConflictPath()
    {
        var problems = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider()
            .GetRequiredService<ProblemDetailsFactory>();

        var (_, problem) = new ApiErrorResponder(problems, new CapturingLogger<ApiErrorResponder>())
            .Describe(new DefaultHttpContext(), new ConflictException("busy"));

        problem!.Extensions.ContainsKey(ApiErrorResponder.ConflictPathMember).ShouldBeFalse();
    }
}
