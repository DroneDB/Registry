using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// Focused unit tests for the entry transfer service: copy (intra-dataset) and transfer
/// (cross-dataset) covering:
///   - storage quota delta on overwrite copy
///   - atomic overwrite ordering (move-to-trash before DDB index removal)
///   - keepSource semantics in Transfer
///   - build folder copy semantics (always copy, never move)
///   - the pending-build retry an entry that arrives starts (copy, transfer, move)
///   - the builds of the main files of the folders a remove or a move touches, which libddb dropped
/// </summary>
[TestFixture]
public class ObjectsManagerCopyTransferTest : TestBase
{
    // Marker exception used to short-circuit Copy/Transfer flows after the
    // assertion-relevant side-effects have been observed, so we don't need
    // to mock the entire downstream pipeline.
    private sealed class TestStopException : Exception
    {
        public TestStopException(string message) : base(message) { }
    }

    private Mock<IDatasetResolver> _utilsMock = null!;
    private Mock<IStorageQuota> _quotaMock = null!;
    private Mock<IAuthManager> _authManagerMock = null!;
    private Mock<IDdbManager> _ddbManagerMock = null!;
    private Mock<ICacheManager> _cacheManagerMock = null!;
    private Mock<IFileSystem> _fsMock = null!;
    private Mock<IBackgroundJobsProcessor> _backgroundJobMock = null!;
    private Mock<IDdbWrapper> _ddbWrapperMock = null!;
    private Mock<IThumbnailGenerator> _thumbsMock = null!;
    private Mock<IJobIndexQuery> _jobIndexQueryMock = null!;
    private Mock<IBuildNotificationRecorder> _notificationsMock = null!;
    private AppSettings _settings = null!;
    private ILogger<ObjectsManager> _logger = null!;

    private Dataset _ds = null!;
    private Dataset _otherDs = null!;
    private Mock<IDDB> _ddbMock = null!;
    private Mock<IDDB> _otherDdbMock = null!;

    private const string OrgSlug = "test-org";
    private const string DsSlug = "test-dataset";
    private const string OtherDsSlug = "test-dataset-2";
    private const string DatasetFolder = "/tmp/datasets/test-org/test-dataset";
    private const string OtherDatasetFolder = "/tmp/datasets/test-org/test-dataset-2";

    [SetUp]
    public void Setup()
    {
        _utilsMock = new Mock<IDatasetResolver>();
        _quotaMock = new Mock<IStorageQuota>();
        _authManagerMock = new Mock<IAuthManager>();
        _ddbManagerMock = new Mock<IDdbManager>();
        _cacheManagerMock = new Mock<ICacheManager>();
        _fsMock = new Mock<IFileSystem>();
        _backgroundJobMock = new Mock<IBackgroundJobsProcessor>();
        _ddbWrapperMock = new Mock<IDdbWrapper>();
        _thumbsMock = new Mock<IThumbnailGenerator>();
        _jobIndexQueryMock = new Mock<IJobIndexQuery>();
        _notificationsMock = new Mock<IBuildNotificationRecorder>();
        _settings = new AppSettings { DatasetsPath = "/tmp/datasets" };
        _logger = CreateTestLogger<ObjectsManager>();

        var org = new Organization { Slug = OrgSlug, Name = "Org", CreationDate = DateTime.UtcNow, OwnerId = "u" };
        _ds = new Dataset
        {
            Slug = DsSlug,
            InternalRef = Guid.NewGuid(),
            CreationDate = DateTime.UtcNow,
            Organization = org
        };
        _otherDs = new Dataset
        {
            Slug = OtherDsSlug,
            InternalRef = Guid.NewGuid(),
            CreationDate = DateTime.UtcNow,
            Organization = org
        };

        _utilsMock.Setup(x => x.GetDatasetAsync(OrgSlug, DsSlug, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(_ds);
        _utilsMock.Setup(x => x.GetDatasetAsync(OrgSlug, OtherDsSlug, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(_otherDs);

        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);

        _ddbMock = new Mock<IDDB>();
        _ddbMock.SetupGet(x => x.DatasetFolderPath).Returns(DatasetFolder);
        _ddbMock.SetupGet(x => x.DerivedFolderPaths).Returns([Path.Combine(DatasetFolder, ".ddb", "build")]);
        _ddbMock.Setup(x => x.GetLocalPath(It.IsAny<string>()))
            .Returns<string>(p => Path.Combine(DatasetFolder, p));
        _ddbMock.SetupBuilds();

        _otherDdbMock = new Mock<IDDB>();
        _otherDdbMock.SetupGet(x => x.DatasetFolderPath).Returns(OtherDatasetFolder);
        _otherDdbMock.SetupGet(x => x.DerivedFolderPaths).Returns([Path.Combine(OtherDatasetFolder, ".ddb", "build")]);
        _otherDdbMock.Setup(x => x.GetLocalPath(It.IsAny<string>()))
            .Returns<string>(p => Path.Combine(OtherDatasetFolder, p));
        _otherDdbMock.SetupBuilds();

        _ddbManagerMock.Setup(x => x.Get(OrgSlug, _ds.InternalRef)).Returns(_ddbMock.Object);
        _ddbManagerMock.Setup(x => x.Get(OrgSlug, _otherDs.InternalRef)).Returns(_otherDdbMock.Object);
    }

    // The build-pending service is the builder default: a real one on the SUT context and these mocks.
    private IEntryTransferService CreateManager() => CreateServices().Transfers;

    private ObjectServices CreateServices() =>
        new ObjectServicesBuilder(TestDb.CreateContext<RegistryContext>())
            .WithLogger(_logger)
            .WithSettings(TestSettings.Options(_settings))
            .WithDdbManager(_ddbManagerMock.Object)
            .WithDatasets(_utilsMock.Object)
            .WithQuota(_quotaMock.Object)
            .WithAuthManager(_authManagerMock.Object)
            .WithCacheManager(_cacheManagerMock.Object)
            .WithFileSystem(_fsMock.Object)
            .WithBackgroundJobs(_backgroundJobMock.Object)
            .WithDdbWrapper(_ddbWrapperMock.Object)
            .WithThumbnailGenerator(_thumbsMock.Object)
            .WithJobIndexQuery(_jobIndexQueryMock.Object)
            .WithBuildNotifications(_notificationsMock.Object)
            .Build();

    // Every write that takes a file away or replaces it waits for an upload that is replacing the same file: `held` is the
    // path the upload holds, in the dataset of the source or (`other`) in the one of a transfer's destination
    [TestCase("move", "a.txt", false)]
    [TestCase("move", "B.txt", false)]
    [TestCase("copy", "b.txt", false)]
    [TestCase("transfer", "a.txt", false)]
    [TestCase("transfer", "b.txt", true)]
    [TestCase("delete", "a.txt", false)]
    [TestCase("delete-batch", "a.txt", false)]
    public async Task AWriteOfAFileThatAnUploadIsReplacing_WaitsForTheUpload(string write, string held, bool other)
    {
        foreach (var ddb in new[] { _ddbMock, _otherDdbMock })
        {
            ddb.Setup(x => x.GetEntry("a.txt"))
                .Returns(new Entry { Path = "a.txt", Type = EntryType.Generic, Size = 10, Hash = "hh" });
            ddb.Setup(x => x.EntryExists("a.txt")).Returns(true);
            ddb.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        }

        // The destination is read back after the write; a transfer asks only whether it is there
        _ddbMock.Setup(x => x.GetEntry("b.txt"))
            .Returns(new Entry { Path = "b.txt", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.EntryExists("b.txt")).Returns(true);
        _fsMock.Setup(x => x.Exists(It.Is<string>(p => p.EndsWith("a.txt", StringComparison.Ordinal)))).Returns(true);
        var services = CreateServices();

        Task writing;
        using (await DatasetFileLocks.AcquireAsync((other ? _otherDs : _ds).InternalRef, [held]))
        {
            writing = write switch
            {
                "move" => services.Commands.MoveAsync(OrgSlug, DsSlug, "a.txt", "b.txt"),
                "copy" => services.Transfers.CopyAsync(OrgSlug, DsSlug, "a.txt", "b.txt", overwrite: true),
                "transfer" => services.Transfers.TransferAsync(OrgSlug, DsSlug, "a.txt", OrgSlug, OtherDsSlug, "b.txt"),
                "delete" => services.Commands.DeleteAsync(OrgSlug, DsSlug, ["a.txt"]),
                _ => services.Commands.DeleteBatchAsync(OrgSlug, DsSlug, ["a.txt"])
            };

            // Only an absence can show that it waits: long enough for a write that is not held to end
            await Should.ThrowAsync<TimeoutException>(() => writing.WaitAsync(TimeSpan.FromMilliseconds(500)));
        }

        await writing.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // A transfer within one dataset to a destination the path rule refuses is refused with the reason of the path, not
    // as a transfer to the same dataset: the path is the first thing a request is told is wrong
    [TestCase(".ddb/x.jpg")]
    [TestCase("../x.jpg")]
    [TestCase("/abs/x.jpg")]
    public async Task Transfer_WithinTheDataset_ToADestinationThePathRuleRefuses_IsRefusedWithThePathsReason(string dest)
    {
        var ex = await Should.ThrowAsync<InvalidDatasetPathException>(() =>
            CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg", OrgSlug, DsSlug, destPath: dest));

        ex.Path.ShouldBe(dest);
        ex.Message.ShouldNotContain("cannot be the same");
    }

    [Test]
    public async Task Transfer_WithinTheDataset_ToAValidDestination_IsRefusedAsTheSameDataset()
    {
        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg", OrgSlug, DsSlug, destPath: "other/x.jpg"));

        ex.Message.ShouldBe("Source and destination cannot be the same");
    }

    // ---------------------------------------------------------------------
    // Copy
    // ---------------------------------------------------------------------

    [Test]
    public async Task Copy_SameSourceAndDest_ThrowsBadRequest()
    {
        var mgr = CreateManager();
        await Should.ThrowAsync<BadRequestException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "a.jpg", "a.jpg"));
    }

    [Test]
    public async Task Copy_DestExists_NoOverwrite_Throws()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 10, Hash = "h1" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg"))
            .Returns(new Entry { Path = "dst.jpg", Type = EntryType.Generic, Size = 5, Hash = "h2" });

        var mgr = CreateManager();
        var ex = await Should.ThrowAsync<ConflictException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg"));
        ex.Message.ShouldContain("overwrite");
    }

    [Test]
    public async Task Copy_CannotCopyIntoDescendant()
    {
        var mgr = CreateManager();
        var ex = await Should.ThrowAsync<BadRequestException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "folder", "folder/inside"));
        ex.Message.ShouldContain("descendants");
    }

    [Test]
    public async Task Copy_Overwrite_ChargesOnlyStorageDelta()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 100, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg"))
            .Returns(new Entry { Path = "dst.jpg", Type = EntryType.Generic, Size = 30, Hash = "hd" });

        long? observedDelta = null;
        _quotaMock.Setup(x => x.CheckOwnerStorageAsync(It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback<string?, long, CancellationToken>((_, d, _) => observedDelta = d)
            .ThrowsAsync(new TestStopException("stop"));

        var mgr = CreateManager();
        await Should.ThrowAsync<TestStopException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg", overwrite: true));

        observedDelta.ShouldBe(70);
    }

    // FR-XC-26, D-039: a copy and a paste are against the quota of the owner of the organization of the destination, not of
    // the user who pastes
    [Test]
    public async Task Copy_IsAgainstTheQuotaOfTheOwnerOfTheOrganization()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 100, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg")).Returns((Entry?)null);
        _quotaMock.Setup(x => x.CheckOwnerStorageAsync("u", 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(QuotaExceededException.OwnerOverQuota(40));

        var ex = await Should.ThrowAsync<QuotaExceededException>(
            () => CreateManager().CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg"));

        ex.Message.ShouldBe("Storage quota exceeded: the owner of this organization has 40 B left.");
        _quotaMock.Verify(x => x.CheckOwnerStorageAsync("u", 100, It.IsAny<CancellationToken>()), Times.Once);
        _fsMock.Verify(x => x.Copy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task Transfer_IsAgainstTheQuotaOfTheOwnerOfTheDestinationOrganization()
    {
        _otherDs.Organization = new Organization { Slug = "dest-org", Name = "Dest", OwnerId = "dest-owner" };
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 100, Hash = "hs" });
        _otherDdbMock.Setup(x => x.GetEntry("src.jpg")).Returns((Entry?)null);
        _quotaMock.Setup(x => x.CheckOwnerStorageAsync("dest-owner", 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(QuotaExceededException.OwnerOverQuota(0));

        await Should.ThrowAsync<QuotaExceededException>(() => CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg",
            OrgSlug, OtherDsSlug, destPath: "src.jpg", overwrite: false, keepSource: true));

        _quotaMock.Verify(x => x.CheckOwnerStorageAsync("u", It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _otherDdbMock.Verify(x => x.AddRaw(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Copy_Overwrite_DeltaClampedToZeroWhenDestLarger()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 10, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg"))
            .Returns(new Entry { Path = "dst.jpg", Type = EntryType.Generic, Size = 50, Hash = "hd" });

        long? observedDelta = null;
        _quotaMock.Setup(x => x.CheckOwnerStorageAsync(It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback<string?, long, CancellationToken>((_, d, _) => observedDelta = d)
            .ThrowsAsync(new TestStopException("stop"));

        var mgr = CreateManager();
        await Should.ThrowAsync<TestStopException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg", overwrite: true));

        observedDelta.ShouldBe(0);
    }

    [Test]
    public async Task Copy_NoOverwrite_ChargesFullSourceSize()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 100, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg")).Returns((Entry?)null);

        long? observedDelta = null;
        _quotaMock.Setup(x => x.CheckOwnerStorageAsync(It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback<string?, long, CancellationToken>((_, d, _) => observedDelta = d)
            .ThrowsAsync(new TestStopException("stop"));

        var mgr = CreateManager();
        await Should.ThrowAsync<TestStopException>(
            () => mgr.CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg"));

        observedDelta.ShouldBe(100);
    }

    [Test]
    public async Task Copy_AtomicOverwrite_MovesDestToTrashBeforeRemovingFromIndex()
    {
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 10, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry("dst.jpg"))
            .Returns(new Entry { Path = "dst.jpg", Type = EntryType.Generic, Size = 10, Hash = "hd" });
        _ddbMock.Setup(x => x.EntryExists("dst.jpg")).Returns(true);

        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);

        var operations = new List<string>();
        _fsMock.Setup(x => x.Move(It.IsAny<string>(), It.Is<string>(s => s.Contains(".trash-"))))
            .Callback(() => operations.Add("fs-move-to-trash"));
        _ddbMock.Setup(x => x.Remove("dst.jpg"))
            .Callback(() => operations.Add("ddb-remove"));

        var mgr = CreateManager();
        try
        {
            await mgr.CopyAsync(OrgSlug, DsSlug, "src.jpg", "dst.jpg", overwrite: true);
        }
        catch
        {
            // downstream may throw because we don't fully mock everything
        }

        operations.ShouldContain("fs-move-to-trash");
        operations.ShouldContain("ddb-remove");
        operations.IndexOf("fs-move-to-trash").ShouldBeLessThan(operations.IndexOf("ddb-remove"));
    }

    /// <summary>
    /// A copy over the dataset cover whose thumbnail cache cannot be invalidated (the cache store is down): the copy is
    /// committed, so it stays and the request succeeds (red before: the failure after the commit rolled the copy back
    /// while the replaced cover had already left the trash, so neither was left).
    /// </summary>
    [Test]
    public async Task Copy_WhoseThumbnailCacheCannotBeInvalidated_KeepsTheCommittedCopy()
    {
        const string cover = "cover.jpg";
        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 10, Hash = "hs" });
        _ddbMock.Setup(x => x.GetEntry(cover))
            .Returns(new Entry { Path = cover, Type = EntryType.Generic, Size = 10, Hash = "hc" });
        _ddbMock.Setup(x => x.EntryExists(cover)).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        _cacheManagerMock.Setup(x => x.RemoveByCategoryAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new IOException("The cache store is down"));

        await CreateManager().CopyAsync(OrgSlug, DsSlug, "src.jpg", cover, overwrite: true);

        // Once: the replaced cover leaves the index when the copy takes its place, never again by a rollback
        _ddbMock.Verify(x => x.Remove(cover), Times.Once);
        _fsMock.Verify(x => x.Delete(Path.Combine(DatasetFolder, cover)), Times.Never);
    }

    // ---------------------------------------------------------------------
    // Transfer
    // ---------------------------------------------------------------------

    [Test]
    public async Task Transfer_KeepSourceTrue_DoesNotRemoveSourceEntry()
    {
        const string sourcePath = "src.jpg";
        const string destPath = "src.jpg";

        _ddbMock.Setup(x => x.GetEntry(sourcePath))
            .Returns(new Entry { Path = sourcePath, Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry(destPath)).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists(destPath)).Returns(true);

        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);

        var mgr = CreateManager();
        await mgr.TransferAsync(OrgSlug, DsSlug, sourcePath, OrgSlug, OtherDsSlug,
            destPath: destPath, overwrite: false, keepSource: true);

        _ddbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.Delete(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        _otherDdbMock.Verify(x => x.AddRaw(destPath), Times.Once);
    }

    [Test]
    public async Task Transfer_KeepSourceFalse_RemovesSourceEntry()
    {
        const string sourcePath = "src.jpg";
        const string destPath = "src.jpg";

        _ddbMock.Setup(x => x.GetEntry(sourcePath))
            .Returns(new Entry { Path = sourcePath, Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry(destPath)).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists(destPath)).Returns(true);

        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);

        var mgr = CreateManager();
        await mgr.TransferAsync(OrgSlug, DsSlug, sourcePath, OrgSlug, OtherDsSlug,
            destPath: destPath, overwrite: false, keepSource: false);

        _ddbMock.Verify(x => x.Remove(It.Is<IReadOnlyList<string>>(p => p.SequenceEqual(new[] { sourcePath }))), Times.Once);
        _otherDdbMock.Verify(x => x.AddRaw(destPath), Times.Once);
    }

    /// <summary>
    /// A move of the dataset cover whose thumbnail cache cannot be invalidated afterwards: the move is complete, so the
    /// request succeeds (red before: it answered 500, and the client retrying it met a source that was gone).
    /// </summary>
    [Test]
    public async Task Transfer_WhoseThumbnailCacheCannotBeInvalidated_Succeeds()
    {
        const string cover = "cover.jpg";
        _ddbMock.Setup(x => x.GetEntry(cover))
            .Returns(new Entry { Path = cover, Type = EntryType.Generic, Size = 10, Hash = "hc" });
        _otherDdbMock.Setup(x => x.GetEntry(cover)).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists(cover)).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        _cacheManagerMock.Setup(x => x.RemoveByCategoryAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new IOException("The cache store is down"));

        await CreateManager().TransferAsync(OrgSlug, DsSlug, cover, OrgSlug, OtherDsSlug, destPath: cover,
            overwrite: false, keepSource: false);

        _otherDdbMock.Verify(x => x.AddRaw(cover), Times.Once);
        _otherDdbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// A move whose source file cannot be deleted once the source is out of its index (a locked or read-only file):
    /// the transfer is complete, the destination stays whole and indexed and the request succeeds; the file left
    /// behind is only logged (red before: the rollback deleted the destination too, while the source index entry
    /// was already gone and its files partly deleted).
    /// </summary>
    [Test]
    public async Task Transfer_WhoseSourceFileCannotBeDeleted_KeepsTheDestinationWholeAndIndexed()
    {
        const string path = "src.jpg";
        var sourceFile = Path.Combine(DatasetFolder, path);
        var destFile = Path.Combine(OtherDatasetFolder, path);

        _ddbMock.Setup(x => x.GetEntry(path))
            .Returns(new Entry { Path = path, Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry(path)).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists(path)).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        _fsMock.Setup(x => x.Delete(sourceFile)).Throws(new IOException("The file is locked"));

        await CreateManager().TransferAsync(OrgSlug, DsSlug, path, OrgSlug, OtherDsSlug,
            destPath: path, overwrite: false, keepSource: false);

        _ddbMock.Verify(x => x.Remove(It.Is<IReadOnlyList<string>>(p => p.SequenceEqual(new[] { path }))), Times.Once);
        _fsMock.Verify(x => x.Delete(sourceFile), Times.Once);
        _otherDdbMock.Verify(x => x.AddRaw(path), Times.Once);
        _otherDdbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.Delete(destFile), Times.Never);
    }

    /// <summary>
    /// The copy of a folder whose files are indexed in one batch and whose folder add then fails: the rollback
    /// removes what the index lists of the copy before it deletes its files (red before: the index kept the rows of
    /// files the rollback had deleted, because the copy counted as indexed only once the whole indexing returned).
    /// </summary>
    [Test]
    public async Task Copy_OfAFolderWhoseLastAddFails_RemovesWhatTheIndexListsOfTheCopy()
    {
        var modified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _ddbMock.Setup(x => x.GetEntry("dir")).Returns(new Entry { Path = "dir", Type = EntryType.Directory });
        _ddbMock.Setup(x => x.GetEntry("copy")).Returns((Entry?)null);
        _ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns(
            [new EntrySummary { Path = "dir/a.jpg", Type = EntryType.Generic, Hash = "ha", Size = 10, ModifiedTime = modified }]);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        _fsMock.Setup(x => x.GetFileSize(It.IsAny<string>())).Returns(10);
        _fsMock.Setup(x => x.GetLastWriteTime(It.IsAny<string>())).Returns(modified);
        _ddbMock.Setup(x => x.AddRawBatchWithOptions(It.IsAny<IReadOnlyList<AddItem>>(), true))
            .Returns(new BatchAddResult());
        _ddbMock.Setup(x => x.AddRaw("copy")).Throws(new DdbException("Cannot add the folder"));
        _ddbMock.Setup(x => x.EntryExists("copy")).Returns(true);

        await Should.ThrowAsync<DdbException>(() => CreateManager().CopyAsync(OrgSlug, DsSlug, "dir", "copy"));

        _ddbMock.Verify(x => x.AddRawBatchWithOptions(
            It.Is<IReadOnlyList<AddItem>>(items => items.Single().Path == "copy/a.jpg"), true), Times.Once);
        _ddbMock.Verify(x => x.Remove("copy"), Times.Once);
    }

    // The caller reads the source dataset (a public one, say) and writes the destination, nothing more
    private void ReadOnlySource()
    {
        _authManagerMock.Setup(x => x.RequestAccess(_ds, AccessType.Write)).ReturnsAsync(false);
        _authManagerMock.Setup(x => x.RequestAccess(_ds, AccessType.Delete)).ReturnsAsync(false);

        _ddbMock.Setup(x => x.GetEntry("src.jpg"))
            .Returns(new Entry { Path = "src.jpg", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry("src.jpg")).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists("src.jpg")).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
    }

    /// <summary>
    /// A transfer that does not keep its source deletes it from the source dataset, so reading that dataset is not
    /// enough: the caller is refused before anything is copied to the destination or removed from the source (red
    /// before: a reader of a public dataset moved its files out into a dataset of their own).
    /// </summary>
    [Test]
    public async Task Transfer_WithoutKeepingTheSource_FromADatasetTheCallerOnlyReads_IsForbidden_AndChangesNothing()
    {
        ReadOnlySource();

        await Should.ThrowAsync<ForbiddenException>(() => CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg",
            OrgSlug, OtherDsSlug, destPath: "src.jpg", overwrite: false, keepSource: false));

        _ddbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.Delete(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        _fsMock.Verify(x => x.Copy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        _otherDdbMock.Verify(x => x.AddRaw(It.IsAny<string>()), Times.Never);
        _ddbManagerMock.Verify(x => x.Get(OrgSlug, _otherDs.InternalRef), Times.Never);
    }

    /// <summary>A transfer that keeps its source is a copy: reading the source dataset is enough.</summary>
    [Test]
    public async Task Transfer_KeepingTheSource_FromADatasetTheCallerOnlyReads_CopiesIt()
    {
        ReadOnlySource();

        await CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg", OrgSlug, OtherDsSlug,
            destPath: "src.jpg", overwrite: false, keepSource: true);

        _otherDdbMock.Verify(x => x.AddRaw("src.jpg"), Times.Once);
        _ddbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
    }

    // The caller may write to the source dataset, not delete from it (a Read/Write member)
    private void WriterWithoutDeleteOnTheSource()
    {
        ReadOnlySource();
        _authManagerMock.Setup(x => x.RequestAccess(_ds, AccessType.Write)).ReturnsAsync(true);
    }

    /// <summary>
    /// Taking the source away is a delete, so write access to the source is not enough either (red before: write access
    /// moved the files out of a dataset whose members may not delete from it).
    /// </summary>
    [Test]
    public async Task Transfer_WithoutKeepingTheSource_FromADatasetTheCallerMayWriteButNotDelete_IsForbidden_AndChangesNothing()
    {
        WriterWithoutDeleteOnTheSource();

        await Should.ThrowAsync<ForbiddenException>(() => CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg",
            OrgSlug, OtherDsSlug, destPath: "src.jpg", overwrite: false, keepSource: false));

        _ddbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
        _fsMock.Verify(x => x.Copy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        _otherDdbMock.Verify(x => x.AddRaw(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Transfer_KeepingTheSource_FromADatasetTheCallerMayWriteButNotDelete_CopiesIt()
    {
        WriterWithoutDeleteOnTheSource();

        await CreateManager().TransferAsync(OrgSlug, DsSlug, "src.jpg", OrgSlug, OtherDsSlug,
            destPath: "src.jpg", overwrite: false, keepSource: true);

        _otherDdbMock.Verify(x => x.AddRaw("src.jpg"), Times.Once);
        _ddbMock.Verify(x => x.Remove(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Transfer_CopiesTheBuildThroughLibddb_NeverByHand()
    {
        const string sourcePath = "cloud.laz";
        const string destPath = "cloud.laz";
        const string hash = "deadbeef";

        _ddbMock.Setup(x => x.GetEntry(sourcePath))
            .Returns(new Entry { Path = sourcePath, Type = EntryType.PointCloud, Size = 10, Hash = hash });
        _ddbMock.SetupBuilds(TestBuilds.Build(DatasetFolder, sourcePath, EntryType.PointCloud, hash,
            BuildState.Complete, TestBuilds.File(ArtifactRoles.PointCloudCopc, "copc/cloud.copc.laz")));
        _otherDdbMock.Setup(x => x.GetEntry(destPath)).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists(destPath)).Returns(true);

        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);

        var mgr = CreateManager();
        await mgr.TransferAsync(OrgSlug, DsSlug, sourcePath, OrgSlug, OtherDsSlug,
            destPath: destPath, overwrite: false, keepSource: false);

        // DDBCopyBuildArtifacts: the artifacts and the pending marker, copied (a build may serve other
        // entries with the same content), never a build folder named by Registry
        _ddbMock.Verify(x => x.CopyBuildArtifactsTo(OtherDatasetFolder, hash), Times.Once);
        _fsMock.Verify(x => x.FolderCopy(It.Is<string>(s => s.Contains(hash)), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        _fsMock.Verify(x => x.FolderMove(It.Is<string>(s => s.Contains(hash)), It.IsAny<string>()), Times.Never);
    }

    // ---------------------------------------------------------------------
    // The pending-build retry of an entry that arrives
    // ---------------------------------------------------------------------

    // The datasets of the pending-build coordinators queued (DdbJobs.BuildPending)
    private List<string> RecordCoordinators()
    {
        var coordinators = new List<string>();
        _backgroundJobMock.Setup(j => j.EnqueueIndexed(
                It.IsAny<System.Linq.Expressions.Expression<Action<Registry.Web.Services.Jobs.DdbJobs>>>(),
                It.IsAny<Registry.Web.Models.IndexPayload>()))
            .Returns<System.Linq.Expressions.Expression<Action<Registry.Web.Services.Jobs.DdbJobs>>,
                Registry.Web.Models.IndexPayload>((job, meta) =>
            {
                if (((System.Linq.Expressions.MethodCallExpression)job.Body).Method.Name ==
                    nameof(Registry.Web.Services.Jobs.DdbJobs.BuildPending))
                    coordinators.Add(meta.DsSlug);
                return "job-" + Guid.NewGuid().ToString("N");
            });
        return coordinators;
    }

    /// <summary>
    /// The transferred file may be what a pending build of the destination waited for (libddb makes that build due
    /// when the file is indexed): the destination's coordinator starts (red before: only the hourly sweep found it).
    /// </summary>
    [Test]
    public async Task Transfer_IntoADatasetWithRetryableWork_StartsTheDestinationsCoordinator()
    {
        _ddbMock.Setup(x => x.GetEntry("model.mtl"))
            .Returns(new Entry { Path = "model.mtl", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry("model.mtl")).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists("model.mtl")).Returns(true);
        _otherDdbMock.Setup(x => x.IsBuildPending()).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        var coordinators = RecordCoordinators();

        await CreateManager().TransferAsync(OrgSlug, DsSlug, "model.mtl", OrgSlug, OtherDsSlug, keepSource: true);

        coordinators.ShouldBe([OtherDsSlug]);
    }

    [Test]
    public async Task Copy_IntoADatasetWithRetryableWork_StartsItsCoordinator()
    {
        _ddbMock.Setup(x => x.GetEntry("old/model.mtl"))
            .Returns(new Entry { Path = "old/model.mtl", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _ddbMock.SetupSequence(x => x.GetEntry("model.mtl"))
            .Returns((Entry?)null)
            .Returns(new Entry { Path = "model.mtl", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _ddbMock.Setup(x => x.IsBuildPending()).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        var coordinators = RecordCoordinators();

        await CreateManager().CopyAsync(OrgSlug, DsSlug, "old/model.mtl", "model.mtl");

        coordinators.ShouldBe([DsSlug]);
    }

    /// <summary>A companion renamed to the name its main file expects unblocks the build that waited for it.</summary>
    [Test]
    public async Task Move_InADatasetWithRetryableWork_StartsItsCoordinator()
    {
        _ddbMock.Setup(x => x.GetEntry("model.mtl.txt"))
            .Returns(new Entry { Path = "model.mtl.txt", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        // The destination is free (EntryExists is false); the entry is read back after the move
        _ddbMock.Setup(x => x.GetEntry("model.mtl"))
            .Returns(new Entry { Path = "model.mtl", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _ddbMock.Setup(x => x.IsBuildPending()).Returns(true);
        var coordinators = RecordCoordinators();

        await CreateServices().Commands.MoveAsync(OrgSlug, DsSlug, "model.mtl.txt", "model.mtl");

        coordinators.ShouldBe([DsSlug]);
    }

    [Test]
    public async Task Move_InADatasetWithNothingToRetry_StartsNoCoordinator()
    {
        _ddbMock.Setup(x => x.GetEntry("a.txt"))
            .Returns(new Entry { Path = "a.txt", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        // The destination is free (EntryExists is false); the entry is read back after the move
        _ddbMock.Setup(x => x.GetEntry("b.txt"))
            .Returns(new Entry { Path = "b.txt", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        var coordinators = RecordCoordinators();

        await CreateServices().Commands.MoveAsync(OrgSlug, DsSlug, "a.txt", "b.txt");

        coordinators.ShouldBeEmpty();
        _ddbMock.Verify(x => x.IsBuildPending(), Times.Once);
    }

    /// <summary>The pending builds listing says which builds wait for files, so a client can tell them apart.</summary>
    [Test]
    public async Task PendingBuilds_TellWhichBuildsWaitForFiles()
    {
        var waiting = Registry.Adapters.Testing.PendingMarkers.Of("model.obj", "h1", 0, "model.mtl");
        waiting.AwaitingFiles = true;
        _ddbMock.Setup(x => x.GetPendingBuildInfo())
            .Returns([waiting, Registry.Adapters.Testing.PendingMarkers.Of("cloud.laz", "h2")]);

        var pending = (await CreateServices().Builds.GetPendingBuildsAsync(OrgSlug, DsSlug)).ToArray();

        pending.Select(p => (p.Path, p.AwaitingFiles)).ShouldBe([("model.obj", true), ("cloud.laz", false)]);
    }
    // ---------------------------------------------------------------------
    // The waits for files of the entries that leave a dataset
    // ---------------------------------------------------------------------

    /// <summary>The entries the waits for files of a dataset ended for, call by call.</summary>
    private List<(string Org, string Ds, string[] Paths)> RecordEndedWaits()
    {
        _ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        var ended = new List<(string, string, string[])>();
        _notificationsMock.Setup(n => n.EntriesLeftAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IReadOnlyCollection<string>, CancellationToken>((org, ds, paths, _) =>
                ended.Add((org, ds, [.. paths])))
            .Returns(Task.CompletedTask);
        return ended;
    }

    private static void ShouldEnd(List<(string Org, string Ds, string[] Paths)> ended, string dsSlug,
        params string[] paths)
    {
        var (org, ds, ends) = ended.ShouldHaveSingleItem();
        (org, ds).ShouldBe((OrgSlug, dsSlug));
        ends.ShouldBe(paths);
    }

    /// <summary>
    /// A deleted entry ends the waits for files of its build and of the builds under it (a folder): the same file
    /// uploaded again is told again when it waits (red before: the wait outlived the entry, and the same content put back
    /// was never told).
    /// </summary>
    [Test]
    public async Task Delete_EndsTheWaitsForFilesOfTheDeletedEntries()
    {
        _ddbMock.Setup(x => x.EntryExists(It.IsAny<string>())).Returns(true);
        var ended = RecordEndedWaits();

        await CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["model.obj", "site"]);

        ShouldEnd(ended, DsSlug, "model.obj", "site");
    }

    [Test]
    public async Task DeleteBatch_EndsTheWaitsForFilesOfTheEntriesItDeleted_NotOfThoseItCouldNotFind()
    {
        _ddbMock.Setup(x => x.EntryExists("model.obj")).Returns(true);
        _ddbMock.Setup(x => x.EntryExists("missing.obj")).Returns(false);
        var ended = RecordEndedWaits();

        await CreateServices().Commands.DeleteBatchAsync(OrgSlug, DsSlug, ["model.obj", "missing.obj"]);

        ShouldEnd(ended, DsSlug, "model.obj");
    }

    /// <summary>An entry moved to another path leaves its old one: the waits of the old path end.</summary>
    [Test]
    public async Task Move_EndsTheWaitsForFilesOfTheOldPath()
    {
        _ddbMock.Setup(x => x.GetEntry("a.obj"))
            .Returns(new Entry { Path = "a.obj", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        // The destination is free (EntryExists is false); the entry is read back after the move
        _ddbMock.Setup(x => x.GetEntry("b.obj"))
            .Returns(new Entry { Path = "b.obj", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        var ended = RecordEndedWaits();

        await CreateServices().Commands.MoveAsync(OrgSlug, DsSlug, "a.obj", "b.obj");

        ShouldEnd(ended, DsSlug, "a.obj");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Transfer_EndsTheWaitsForFilesOfTheSource_OnlyWhenItLeavesItsDataset(bool keepSource)
    {
        _ddbMock.Setup(x => x.GetEntry("src.obj"))
            .Returns(new Entry { Path = "src.obj", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _otherDdbMock.Setup(x => x.GetEntry("src.obj")).Returns((Entry?)null);
        _otherDdbMock.Setup(x => x.EntryExists("src.obj")).Returns(true);
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns(true);
        _fsMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        var ended = RecordEndedWaits();

        await CreateManager().TransferAsync(OrgSlug, DsSlug, "src.obj", OrgSlug, OtherDsSlug, keepSource: keepSource);

        if (keepSource)
            ended.ShouldBeEmpty();
        else
            ShouldEnd(ended, DsSlug, "src.obj");
    }

    /// <summary>The entries are gone already: a database that cannot end the waits does not fail the delete.</summary>
    [Test]
    public async Task Delete_WhoseWaitsCannotBeEnded_StillSucceeds()
    {
        _ddbMock.Setup(x => x.EntryExists(It.IsAny<string>())).Returns(true);
        _ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        _notificationsMock.Setup(n => n.EntriesLeftAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.Data.Sqlite.SqliteException("database down", 10));

        await Should.NotThrowAsync(() => CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["model.obj"]));

        _ddbMock.Verify(x => x.Remove("model.obj"), Times.Once);
    }

    // ---------------------------------------------------------------------
    // The order of a delete: the disk, then the index
    // ---------------------------------------------------------------------

    private static readonly string PrjLocal = Path.Combine(DatasetFolder, "site.prj");

    // The file site.prj, indexed and on the disk; the steps of the delete as they happen, in `steps`
    private List<string> IndexedPrjOnDisk()
    {
        var steps = new List<string>();
        var onDisk = new HashSet<string>(StringComparer.Ordinal) { PrjLocal };
        _ddbMock.Setup(x => x.EntryExists("site.prj")).Returns(true);
        _ddbMock.Setup(x => x.GetEntry("site.prj"))
            .Returns(new Entry { Path = "site.prj", Type = EntryType.Generic, Size = 10, Hash = "hh" });
        _ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        _ddbMock.Setup(x => x.Remove("site.prj"))
            .Callback(() => steps.Add(onDisk.Contains(PrjLocal) ? "index forgets, file there" : "index forgets"));
        _fsMock.Setup(x => x.Exists(It.IsAny<string>())).Returns((string p) => onDisk.Contains(p));
        _fsMock.Setup(x => x.Move(It.IsAny<string>(), It.IsAny<string>())).Callback((string from, string to) =>
        {
            onDisk.Remove(from).ShouldBeTrue(from);
            onDisk.Add(to);
            steps.Add(from == PrjLocal ? "set aside" : to == PrjLocal ? "put back" : "move " + from);
        });
        _fsMock.Setup(x => x.Delete(It.IsAny<string>())).Callback((string p) =>
        {
            onDisk.Remove(p).ShouldBeTrue(p);
            steps.Add(p.StartsWith(PrjLocal + ".trash-", StringComparison.Ordinal) ? "trash deleted" : "deleted " + p);
        });
        return steps;
    }

    /// <summary>
    /// libddb reads the .shp of a removed .prj again inside the removal, and GDAL finds a .prj that is still on the disk by
    /// its name: the file leaves the folder before the index forgets it (red before: the index forgot it with the file
    /// there, and the .shp kept the extent and the place read with the .prj).
    /// </summary>
    [Test]
    public async Task Delete_TheFileLeavesItsFolderBeforeTheIndexForgetsIt()
    {
        var steps = IndexedPrjOnDisk();

        await CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["site.prj"]);

        steps.ShouldBe(["set aside", "index forgets", "trash deleted"]);
    }

    /// <summary>The index refuses the removal (busy): the file comes back where it was, and the error is the answer.</summary>
    [Test]
    public async Task Delete_RefusedByTheIndex_PutsTheFileBack()
    {
        var steps = IndexedPrjOnDisk();
        _ddbMock.Setup(x => x.Remove("site.prj")).Throws(new InvalidOperationException("database is locked"));

        await Should.ThrowAsync<InvalidOperationException>(() =>
            CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["site.prj"]));

        steps.ShouldBe(["set aside", "put back"]);
        _fsMock.Verify(x => x.Delete(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// Another request removed the entry after this one found it: the entry is gone either way, so what this request set
    /// aside is deleted, and the answer is the path that is not there.
    /// </summary>
    [Test]
    public async Task Delete_OfAnEntryAnotherRequestRemoved_DeletesWhatItSetAside()
    {
        var steps = IndexedPrjOnDisk();
        var removed = false;
        _ddbMock.Setup(x => x.EntryExists("site.prj")).Returns(() => !removed);
        _ddbMock.Setup(x => x.Remove("site.prj")).Callback(() => removed = true)
            .Throws(new InvalidOperationException("No matching entries"));

        await Should.ThrowAsync<BadRequestException>(() =>
            CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["site.prj"]));

        steps.ShouldBe(["set aside", "trash deleted"]);
    }

    // ---------------------------------------------------------------------
    // The main files of the folders a remove or a move touches
    // ---------------------------------------------------------------------

    private static bool IsMainFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".shp" or ".dxf" or ".dwg";

    /// <summary>
    /// Indexes the entries (a path that ends with '/' is a folder), which a move or a remove then changes as the index
    /// does. The main files are buildable: those of <paramref name="dropped"/> not built (libddb dropped their build
    /// when a companion file of their folder went or came, or a move made them), the others built. Records the builds
    /// queued; the job index lists them as unfinished.
    /// </summary>
    private List<QueuedDdbJob> SetupFolders(string[] entries, params string[] dropped)
    {
        // Path and whether it is a folder
        var index = entries.Select(e => (Path: e.TrimEnd('/'), IsFolder: e.EndsWith('/'))).ToList();
        bool Within(string path, string top) => path == top || path.StartsWith(top + "/", StringComparison.Ordinal);

        _ddbMock.Setup(x => x.EntryExists(It.IsAny<string>())).Returns((string path) => index.Any(e => e.Path == path));
        _ddbMock.Setup(x => x.GetEntry(It.IsAny<string>())).Returns((string path) =>
            index.Where(e => e.Path == path).Select(e => new Entry
                { Path = path, Type = e.IsFolder ? EntryType.Directory : EntryType.Generic, Hash = "hh" }).FirstOrDefault());
        _ddbMock.Setup(x => x.Move(It.IsAny<string>(), It.IsAny<string>())).Callback((string from, string to) =>
            index = [.. index.Select(e => Within(e.Path, from) ? (to + e.Path[from.Length..], e.IsFolder) : e)]);
        _ddbMock.Setup(x => x.Remove(It.IsAny<string>())).Callback((string path) =>
            index.RemoveAll(e => Within(e.Path, path)));

        // A folder's own entries (those whose name matches the pattern, in any letter case), or all the entries under it
        _ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns((EntryQuery query) => index
            .Where(e => query.Recursive
                ? e.Path.StartsWith((query.Path ?? "") + "/", StringComparison.Ordinal)
                : (Path.GetDirectoryName(e.Path) ?? "") == (query.Path ?? "") &&
                  (query.NamePattern == null || System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(e.Path),
                      "^" + System.Text.RegularExpressions.Regex.Escape(query.NamePattern)
                          .Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                      System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            .Select(e => new EntrySummary
            {
                Path = e.Path, Hash = "hash-of-" + e.Path,
                Type = e.IsFolder ? EntryType.Directory : IsMainFile(e.Path) ? EntryType.Vector : EntryType.Generic
            })
            .ToArray());

        _ddbMock.SetupBuilds([.. entries.Concat(dropped).Distinct().Where(IsMainFile)
            .Select(p => TestBuilds.Build(DatasetFolder, p, EntryType.Vector, "hash-of-" + p,
                dropped.Contains(p) ? BuildState.None : BuildState.Complete))]);

        var queued = new List<QueuedDdbJob>();
        _backgroundJobMock = QueuedDdbJobs.Capture(queued);
        _jobIndexQueryMock.Setup(x => x.GetActivePathsAsync(OrgSlug, DsSlug, "build",
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, IReadOnlyCollection<string> asked, CancellationToken _) =>
                queued.Select(j => j.Path!).Where(asked.Contains).ToHashSet());
        _jobIndexQueryMock.WithLatestJobsFrom(OrgSlug, DsSlug);
        return queued;
    }

    private Task<EntryDto> MoveAsync(string source, string dest) =>
        CreateServices().Commands.MoveAsync(OrgSlug, DsSlug, source, dest);

    /// <summary>
    /// The drawing that lost its .prj and the shapefile that got it are built now: libddb dropped their builds, and
    /// before, nothing queued the build of the shapefile, and only a .prj queued that of a drawing. The files of the
    /// two folders that are built, and those of other folders, are not built again.
    /// </summary>
    [Test]
    public async Task Move_OfACompanionFile_BuildsTheMainFilesOfItsOldAndItsNewFolderThatAreNotBuilt()
    {
        var queued = SetupFolders(["old/site.prj", "old/site.dxf", "old/site.dbf", "old/other.dxf",
            "new/site.SHP", "new/other.shp", "site.dwg"], "old/site.dxf", "new/site.SHP");

        await MoveAsync("old/site.prj", "new/site.prj");

        queued.Select(j => (j.Method, j.Path, j.Meta.Hash)).ShouldBe([
            (nameof(Registry.Web.Services.Jobs.DdbJobs.Build), "old/site.dxf", "hash-of-old/site.dxf"),
            (nameof(Registry.Web.Services.Jobs.DdbJobs.Build), "new/site.SHP", "hash-of-new/site.SHP")
        ]);
    }

    /// <summary>
    /// A .dbf moved from one shapefile to another: both shapefiles lose their build in libddb, and each gets one
    /// (before: none, as for every companion file but a .prj). A shapefile of a folder the move did not touch is not
    /// built.
    /// </summary>
    [Test]
    public async Task Move_OfADbf_BuildsTheShapefilesOfItsOldAndItsNewFolder()
    {
        var queued = SetupFolders(["old/site.dbf", "old/site.shp", "new/site.shp", "new/other.shp", "other/x.shp"],
            "old/site.shp", "new/site.shp", "other/x.shp");

        await MoveAsync("old/site.dbf", "new/site.dbf");

        queued.Select(j => (j.Path, j.Force)).ShouldBe([("old/site.shp", false), ("new/site.shp", false)]);
    }

    [Test]
    public async Task Move_WhoseFoldersHaveEveryMainFileBuilt_BuildsNothing()
    {
        var queued = SetupFolders(["old/site.dxf", "old/site.dbf", "new/site.dxf"]);

        await MoveAsync("old/site.dbf", "new/site.dbf");

        queued.ShouldBeEmpty();
    }

    /// <summary>A main file whose last build failed is not built again because another file of its folder moved.</summary>
    [Test]
    public async Task Move_BesideAMainFileWhoseLastBuildFailed_DoesNotBuildItAgain()
    {
        var queued = SetupFolders(["old/site.dbf", "old/site.shp", "old/broken.shp"], "old/site.shp", "old/broken.shp");
        _jobIndexQueryMock.WithLatestJobsFrom(OrgSlug, DsSlug, new JobIndex
        {
            JobId = "1", OrgSlug = OrgSlug, DsSlug = DsSlug, Path = "old/broken.shp", ToolId = "build",
            CurrentState = "Failed", CreatedAtUtc = DateTime.UtcNow
        });

        await MoveAsync("old/site.dbf", "old/renamed.dbf");

        queued.Select(j => j.Path).ShouldBe(["old/site.shp"]);
    }

    /// <summary>A main file that a task already builds gets no second build.</summary>
    [Test]
    public async Task Delete_BesideAMainFileThatATaskBuilds_QueuesNoSecondBuild()
    {
        var queued = SetupFolders(["old/site.dbf", "old/site.shp"], "old/site.shp");
        _jobIndexQueryMock.Setup(x => x.GetActivePathsAsync(OrgSlug, DsSlug, "build",
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["old/site.shp"]);

        await CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, ["old/site.dbf"]);

        queued.ShouldBeEmpty();
    }

    /// <summary>The drawing and its .prj move together, also in a folder that is named like a .prj.</summary>
    [TestCase("old", "new")]
    [TestCase("site.prj", "other.prj")]
    public async Task Move_OfAFolder_RebuildsNoDrawing(string source, string dest)
    {
        var queued = SetupFolders([source + "/", "site.dxf", "other.dxf", source + "/a.prj", source + "/a.dxf"]);

        await MoveAsync(source, dest);

        queued.ShouldBeEmpty();
    }

    /// <summary>The drawing is in the folder of both paths of a .prj renamed in letter case: one build.</summary>
    [Test]
    public async Task Move_OfAPrjThatChangesOnlyTheCaseOfItsExtension_RebuildsItsDrawingOnce()
    {
        var queued = SetupFolders(["site.prj", "site.dxf"], "site.dxf");

        await MoveAsync("site.prj", "site.PRJ");

        queued.Select(j => j.Path).ShouldBe(["site.dxf"]);
    }

    /// <summary>A .prj renamed to a shapefile is built as one, once, and the drawing that lost it is built too.</summary>
    [Test]
    public async Task Move_OfAPrjThatBecomesAShapefile_BuildsItOnce()
    {
        var queued = SetupFolders(["site.prj", "site.dxf"], "site.shp", "site.dxf");

        await MoveAsync("site.prj", "site.shp");

        queued.Select(j => j.Path).ShouldBe(["site.shp", "site.dxf"]);
    }

    /// <summary>
    /// A file renamed to a .prj is a companion file of its drawing, whose build libddb drops: the drawing gets one
    /// build, for the drawing, and the .prj none of its own.
    /// </summary>
    [Test]
    public async Task Move_OfAFileThatBecomesAPrj_BuildsItsDrawingOnce()
    {
        var queued = SetupFolders(["site.txt", "site.dxf"], "site.dxf");
        var drawing = TestBuilds.Build(DatasetFolder, "site.dxf", EntryType.Vector, "hash-of-site.dxf", BuildState.None);
        _ddbMock.SetupBuilds(drawing,
            new EntryBuildArtifacts { Path = "site.prj", Exists = true, Hash = "hh", Build = drawing.Build });

        await MoveAsync("site.txt", "site.prj");

        queued.Select(j => j.Path).ShouldBe(["site.dxf"]);
    }

    /// <summary>
    /// The deleted .dbf of a built shapefile: libddb drops the build of the .shp, and one build of it is queued (before,
    /// none: the shapefile showed "queued" with no task). A shapefile of another folder is not built.
    /// </summary>
    [TestCase("old/site.dbf")]
    [TestCase("old/site.shx")]
    [TestCase("old/site.prj")]
    public async Task Delete_OfACompanionFile_BuildsItsMainFileOnce(string companion)
    {
        var queued = SetupFolders(["old/site.dbf", "old/site.shx", "old/site.prj", "old/site.shp", "site.shp"],
            "old/site.shp", "site.shp");

        await CreateServices().Commands.DeleteAsync(OrgSlug, DsSlug, [companion]);

        queued.Select(j => (j.Path, j.Force)).ShouldBe([("old/site.shp", false)]);
    }
}
