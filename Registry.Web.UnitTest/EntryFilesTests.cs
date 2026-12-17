using System.IO;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Services.Objects;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The local files of an entry: a folder that exists only in the index (made with New folder) has nothing to copy or
/// to move on the disk, a folder with files and a file are handled as ever.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~EntryFilesTests"
/// </summary>
[TestFixture]
public class EntryFilesTests
{
    private const string Source = "/data/ds/drafts";
    private const string Dest = "/data/ds/final";

    private Mock<IFileSystem> _fs = null!;

    [SetUp]
    public void SetUp() => _fs = new Mock<IFileSystem>();

    [Test]
    public void HasLocalFiles_IsFalseOnlyForAFolderThatIsNotOnTheDisk()
    {
        _fs.Setup(f => f.FolderExists(Source)).Returns(false);
        _fs.Setup(f => f.FolderExists("/data/ds/album")).Returns(true);

        _fs.Object.HasLocalFiles(Source, isFolder: true).ShouldBeFalse();
        _fs.Object.HasLocalFiles("/data/ds/album", isFolder: true).ShouldBeTrue();
        // A file is always expected on the disk: a missing one is the failure of what reads it
        _fs.Object.HasLocalFiles("/data/ds/missing.txt", isFolder: false).ShouldBeTrue();
    }

    [Test]
    public void MoveEntry_OfAFolderThatIsNotOnTheDisk_MovesAndCreatesNothing()
    {
        _fs.Setup(f => f.FolderExists(Source)).Returns(false);

        _fs.Object.MoveEntry(Source, Dest, isFolder: true).ShouldBeFalse();

        _fs.Verify(f => f.FolderMove(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _fs.Verify(f => f.EnsureParentFolderExists(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void MoveEntry_OfAFolderOnTheDisk_CreatesTheFolderAboveAndMovesIt()
    {
        _fs.Setup(f => f.FolderExists(Source)).Returns(true);

        _fs.Object.MoveEntry(Source, Dest, isFolder: true).ShouldBeTrue();

        _fs.Verify(f => f.EnsureParentFolderExists(Dest), Times.Once);
        _fs.Verify(f => f.FolderMove(Source, Dest), Times.Once);
    }

    [Test]
    public void MoveEntry_OfAFile_MovesTheFile()
    {
        _fs.Object.MoveEntry("/data/ds/a.txt", "/data/ds/b.txt", isFolder: false).ShouldBeTrue();

        _fs.Verify(f => f.Move("/data/ds/a.txt", "/data/ds/b.txt"), Times.Once);
        _fs.Verify(f => f.FolderMove(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void MissingFoldersAbove_AreTheFoldersUpToTheFirstOneOnTheDisk_TheInnermostFirst()
    {
        _fs.Setup(f => f.FolderExists("/data/ds")).Returns(true);

        _fs.Object.MissingFoldersAbove("/data/ds/new1/new2/a.txt").ShouldBe(["/data/ds/new1/new2", "/data/ds/new1"]);
    }

    [Test]
    public void MissingFoldersAbove_APathInTheSeparatorOfTheOs_KeepsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "data", "ds");
        _fs.Setup(f => f.FolderExists(root)).Returns(true);

        _fs.Object.MissingFoldersAbove(Path.Combine(root, "new1", "new2", "a.txt"))
            .ShouldBe([Path.Combine(root, "new1", "new2"), Path.Combine(root, "new1")]);
    }

    [Test]
    public void RemoveEmptyFolders_StopsAtTheFirstFolderThatHoldsAnything_AndNeverDeletesItsContent()
    {
        _fs.Setup(f => f.FolderExists(It.IsAny<string>())).Returns(true);
        _fs.Setup(f => f.EnumerateFileSystemEntries("/data/ds/new1/new2", "*", System.IO.SearchOption.TopDirectoryOnly))
            .Returns([]);
        _fs.Setup(f => f.EnumerateFileSystemEntries("/data/ds/new1", "*", System.IO.SearchOption.TopDirectoryOnly))
            .Returns(["/data/ds/new1/other.txt"]);

        _fs.Object.RemoveEmptyFolders(["/data/ds/new1/new2", "/data/ds/new1", "/data/ds/new0"]);

        _fs.Verify(f => f.FolderDelete("/data/ds/new1/new2", false), Times.Once);
        _fs.Verify(f => f.FolderDelete("/data/ds/new1", It.IsAny<bool>()), Times.Never);
        _fs.Verify(f => f.FolderDelete("/data/ds/new0", It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public void CopyEntry_OfAFolderThatIsNotOnTheDisk_MakesAnEmptyFolder()
    {
        _fs.Setup(f => f.FolderExists(Source)).Returns(false);

        _fs.Object.CopyEntry(Source, Dest, isFolder: true);

        _fs.Verify(f => f.FolderCreate(Dest), Times.Once);
        _fs.Verify(f => f.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Test]
    public void CopyEntry_OfAFolderOnTheDisk_CopiesTheTree()
    {
        _fs.Setup(f => f.FolderExists(Source)).Returns(true);

        _fs.Object.CopyEntry(Source, Dest, isFolder: true);

        _fs.Verify(f => f.FolderCopy(Source, Dest, It.IsAny<bool>(), It.IsAny<bool>()), Times.Once);
        _fs.Verify(f => f.FolderCreate(It.IsAny<string>()), Times.Never);
    }
}
