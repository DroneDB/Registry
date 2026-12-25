using Registry.Web.Services.Jobs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

/// <summary>
/// Upload pipeline: bundles (C.2), pre-checks before the first byte (E.2), receipts for a
/// lost response (E.4), and the dataset lookup cache with its EF hook.
/// </summary>
[TestFixture]
public class UploadManagerTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    private string _root = null!;
    private Dataset _dataset = null!;
    private Mock<IDatasetResolver> _utils = null!;
    private Mock<IStorageQuota> _quota = null!;
    private Mock<IAuthManager> _auth = null!;
    private Mock<IDDB> _ddb = null!;
    private Mock<IDatasetIndexQueue> _queue = null!;
    private Mock<IDatasetChangeCoalescer> _changes = null!;
    private TestReceiptStore _receiptDb = null!;
    private IUploadReceiptStore _receipts = null!;
    private AppSettings _settings = null!;
    private int _enqueues, _evaluations;
    private long _used, _limit = long.MaxValue;

    [SetUp]
    public void SetUp()
    {
        _enqueues = _evaluations = 0;
        _used = 0;
        _limit = long.MaxValue;
        _root = Path.Combine(Path.GetTempPath(), "upl-mgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid(), Organization = new Organization { Slug = Org } };
        _settings = new AppSettings
        {
            DatasetsPath = _root,
            Import = new ImportSettings { BlockedFileExtensions = [".exe"] }
        };

        _utils = new Mock<IDatasetResolver>();
        _quota = new Mock<IStorageQuota>();
        _utils.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(_dataset);
        _quota.Setup(u => u.GetOwnerStorageLimitAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).Returns(() =>
        {
            Interlocked.Increment(ref _evaluations);
            return Task.FromResult<UserStorageInfo?>(new UserStorageInfo { Used = _used, Total = _limit });
        });

        _auth = new Mock<IAuthManager>();
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), AccessType.Write)).ReturnsAsync(true);
        _auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(new User { Id = "u1" });

        _ddb = new Mock<IDDB>();
        _ddb.SetupGet(d => d.DatasetFolderPath).Returns(_root);
        _ddb.SetupBuilds();
        _ddb.Setup(d => d.GetLocalPath(It.IsAny<string>())).Returns<string>(p => Path.Combine(_root, p));

        _queue = new Mock<IDatasetIndexQueue>();
        _queue.Setup(q => q.BeginUpload(It.IsAny<DatasetKey>())).Returns(() => new TestTicket());
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                Interlocked.Increment(ref _enqueues);
                ticket?.End();
                return items.Select(i => i.Path.Contains("corrupt")
                    ? new IndexOutcome(null, new DdbException("[GDAL] corrupt"))
                    : new IndexOutcome(new Entry { Path = i.Path, Hash = i.Hint?.Sha256, Type = EntryType.Generic }, null)).ToArray();
            });

        _changes = new Mock<IDatasetChangeCoalescer>();
        _receiptDb = new TestReceiptStore();
        _receipts = _receiptDb.Store;
    }

    [TearDown]
    public void TearDown()
    {
        _receiptDb.Dispose();
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private sealed class TestTicket : UploadTicket
    {
        protected override void OnEnded() { }
    }

    private UploadManager CreateManager(IBackgroundJobsProcessor? backgroundJobs = null,
        IDatasetIndexQueue? queue = null)
    {
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, _dataset.InternalRef)).Returns(_ddb.Object);
        var options = Microsoft.Extensions.Options.Options.Create(_settings);
        var context = TestDb.CreateContext<RegistryContext>();
        var jobs = backgroundJobs ?? Mock.Of<IBackgroundJobsProcessor>();
        var buildPending = new BuildPendingService(new DatasetSweep(context), ddbManager.Object, jobs, Mock.Of<ICacheManager>(), TestJobs.NewStorage(), NullLogger<BuildPendingService>.Instance);

        return TestUploads.Create(_auth.Object,
            new DatasetAccessResolver(_utils.Object, _auth.Object, ddbManager.Object, TestPaths.Policy),
            new Registry.Adapters.FileSystem(), TestSettings.Options<ThumbnailOptions>(options), TestSettings.Options<ImportSettings>(options), TestJobs.Scheduler(jobs, buildPending, userId: "u"),
            TestUploads.Guard(new UploadQuotaLedger(TimeSpan.FromMinutes(1)), _quota.Object), _changes.Object,
            _receipts, queue ?? _queue.Object);
    }

    private static async Task<IReadOnlyList<StreamedPart>> Stream(UploadManager uploads,
        Services.Uploads.UploadRequestContext ctx, params string[] paths)
    {
        var parts = new List<StreamedPart>();
        foreach (var path in paths)
            parts.Add(new StreamedPart(path, await uploads.StreamAsync(ctx, new MemoryStream(Encoding.UTF8.GetBytes(path)))));
        return parts;
    }

    [Test]
    public async Task Bundle_IsOneQuotaDecision_OneIndexBatch_AndOneInvalidation()
    {
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds, 4096);

        var results = await uploads.CommitAsync(ctx, await Stream(uploads, ctx, "a/1.txt", "a/2.txt", "a/3.txt"));

        results.Select(r => r.Status).ShouldBe([201, 201, 201]);
        results.Select(r => r.Entry!.Path).ShouldBe(["a/1.txt", "a/2.txt", "a/3.txt"]);
        File.Exists(Path.Combine(_root, "a/2.txt")).ShouldBeTrue();
        _enqueues.ShouldBe(1);
        _evaluations.ShouldBe(1);
        _changes.Verify(c => c.FilesAdded(Org, Ds, It.Is<IEnumerable<string>>(p => p.Count() == 3)), Times.Once);
    }

    /// <summary>
    /// The .mtl an .obj waited for is uploaded on its own: nothing builds an .mtl, so no build ends to retry the .obj.
    /// The upload starts the pending-build coordinator itself, once, and not again while it is live (red before: the
    /// .obj waited for the hourly sweep).
    /// </summary>
    [Test]
    public async Task UploadOfAFileNothingBuilds_IntoADatasetWithRetryableWork_StartsExactlyOneCoordinator()
    {
        _ddb.Setup(d => d.IsBuildPending()).Returns(true);
        var methods = new List<string>();
        var statuses = new Dictionary<string, JobStatus>();
        var jobs = new Mock<IBackgroundJobsProcessor>();
        jobs.Setup(j => j.EnqueueIndexed(It.IsAny<System.Linq.Expressions.Expression<Action<DdbJobs>>>(),
                It.IsAny<Registry.Web.Models.IndexPayload>()))
            .Returns<System.Linq.Expressions.Expression<Action<DdbJobs>>, Registry.Web.Models.IndexPayload>((job, _) =>
            {
                methods.Add(((System.Linq.Expressions.MethodCallExpression)job.Body).Method.Name);
                var id = "job-" + methods.Count;
                statuses[id] = JobStatus.Enqueued;
                return id;
            });
        jobs.Setup(j => j.GetJobStatus(It.IsAny<string>()))
            .Returns<string>(id => statuses.GetValueOrDefault(id, JobStatus.Unknown));
        var uploads = CreateManager(jobs.Object);

        foreach (var path in new[] { "model.mtl", "texture.txt" })
        {
            using var ctx = await uploads.BeginAsync(Org, Ds);
            (await uploads.CommitAsync(ctx, await Stream(uploads, ctx, path))).Single().Status
                .ShouldBe(StatusCodes.Status201Created);
        }

        methods.ShouldBe([nameof(DdbJobs.BuildPending)], "one coordinator; the second upload found it live");
    }

    [Test]
    public async Task UploadIntoADatasetWithNothingToRetry_StartsNoCoordinator()
    {
        var jobs = new Mock<IBackgroundJobsProcessor>();
        var uploads = CreateManager(jobs.Object);
        using var ctx = await uploads.BeginAsync(Org, Ds);

        await uploads.CommitAsync(ctx, await Stream(uploads, ctx, "model.mtl"));

        _ddb.Verify(d => d.IsBuildPending(), Times.Once);
        jobs.Verify(j => j.EnqueueIndexed(It.IsAny<System.Linq.Expressions.Expression<Action<DdbJobs>>>(),
            It.IsAny<Registry.Web.Models.IndexPayload>()), Times.Never);
    }

    [Test]
    public async Task Bundle_ReportsEachFile_AndAFailureFailsOnlyItsFile()
    {
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var results = await uploads.CommitAsync(ctx,
            await Stream(uploads, ctx, "ok.txt", "tool.exe", ".ddb/evil.txt", "corrupt.tif"));

        results[0].Status.ShouldBe(StatusCodes.Status201Created);
        results[1].Status.ShouldBe(StatusCodes.Status400BadRequest);           // blocked extension
        results[2].Status.ShouldBe(StatusCodes.Status400BadRequest);           // reserved path (was 500)
        results[3].Error.ShouldNotBeNull();                                    // index failure
        File.Exists(Path.Combine(_root, "ok.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "tool.exe")).ShouldBeFalse();
        // The file that failed to index is quarantined, not left untracked
        File.Exists(Path.Combine(_root, "corrupt.tif")).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(_root, IDDB.UploadsFolderName, IDDB.QuarantineFolderName)).Length.ShouldBe(1);
        // No temp file is left behind
        Directory.GetFiles(Path.Combine(_root, IDDB.UploadsFolderName), "*.tmp").ShouldBeEmpty();
    }

    private void IndexWriteFailsOnce(Func<Exception> failure)
    {
        var calls = 0;
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .Returns((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                ticket?.End();
                if (Interlocked.Increment(ref calls) == 1)
                    throw failure();
                return Task.FromResult<IReadOnlyList<IndexOutcome>>([.. items.Select(i =>
                    new IndexOutcome(new Entry { Path = i.Path, Hash = i.Hint?.Sha256, Type = EntryType.Generic }, null))]);
            });
    }

    // A request that adds a file without replacing one (what POST /obj does without the overwrite field)
    private static async Task<IReadOnlyList<StreamedPart>> StreamNew(UploadManager uploads,
        Services.Uploads.UploadRequestContext ctx, string path, string content = "new") =>
        [new StreamedPart(path, await uploads.StreamAsync(ctx, new MemoryStream(Encoding.UTF8.GetBytes(content))),
            Overwrite: false)];

    // The index queue of the dataset of the tests (deadline: one second) over a native index the test can hold
    private (DatasetIndexQueue Queue, HeldIndex Index) RealQueue()
    {
        var index = new HeldIndex(_ddb);
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, _dataset.InternalRef)).Returns(_ddb.Object);
        var queue = TestIndexQueues.Create(ddbManager.Object,
            new IndexQueueSettings { BatchWindowMs = 20, MaxBatchSize = 64, EnqueueTimeoutSeconds = 1 });
        return (queue, index);
    }

    private Task Drained(DatasetIndexQueue queue) => queue.DrainedAsync(new DatasetKey(Org, _dataset.InternalRef));

    private static async Task<UploadPartResultDto> Upload(UploadManager uploads, string path, string content,
        string? uploadId = null, bool overwrite = false)
    {
        using var ctx = await uploads.BeginAsync(Org, Ds, uploadId: uploadId);
        var file = await uploads.StreamAsync(ctx, new MemoryStream(Encoding.UTF8.GetBytes(content)));
        return (await uploads.CommitAsync(ctx, [new StreamedPart(path, file, Overwrite: overwrite)])).Single();
    }

    /// <summary>
    /// The dataset index is locked for longer than the deadline and two native attempts: the batch takes the file at
    /// once, the request answers 503 while that batch is still writing, and the batch fails after it. The file is
    /// taken out of the dataset then, and its size given back: the retry, with the same upload id or a new one and
    /// without overwrite, meets a free name (red before: the file stayed unindexed in the dataset, and the retry was
    /// refused with 409 and its conflictPath).
    /// </summary>
    [Test]
    public async Task AnIndexWriteThatOutlastsTheDeadline_AndThenFails_LeavesNoUnindexedFile_AndTheRetryIsNotAClash(
        [Values] bool sameUploadId)
    {
        _limit = 10;
        var (queue, index) = RealQueue();
        using var _ = queue;
        var uploads = CreateManager(queue: queue);
        var late = Path.Combine(_root, "late.txt");
        var hold = index.HoldNext();

        (await Upload(uploads, "late.txt", "first", "late-upload-1")).Status
            .ShouldBe(StatusCodes.Status503ServiceUnavailable);
        hold.Started.IsCompleted.ShouldBeTrue("the batch took the file before the deadline");
        File.Exists(late).ShouldBeTrue("the batch is still writing it");

        hold.Busy();
        await Drained(queue);

        File.Exists(late).ShouldBeFalse();
        index.IsIndexed("late.txt").ShouldBeFalse();
        Directory.GetFiles(Path.Combine(_root, IDDB.UploadsFolderName), "*", SearchOption.AllDirectories)
            .ShouldBeEmpty("neither a temp file nor a quarantined one");

        var retry = await Upload(uploads, "late.txt", "second", sameUploadId ? "late-upload-1" : "late-upload-2");

        retry.Status.ShouldBe(StatusCodes.Status201Created);
        File.ReadAllText(late).ShouldBe("second");
        index.WritesOf("late.txt").ShouldBe(1);
    }

    /// <summary>
    /// The batch that outlasted the deadline indexes the file after all: it stays, indexed once, and keeps its size in
    /// the quota. A retry without overwrite is then a clash with an entry the listing shows (the client offers to replace
    /// it), as for any name that exists; with overwrite it replaces the file.
    /// </summary>
    [Test]
    public async Task AnIndexWriteThatOutlastsTheDeadline_AndThenSucceeds_IndexesTheFileOnce_AndKeepsItsSize()
    {
        _limit = 10;
        var (queue, index) = RealQueue();
        using var _ = queue;
        var uploads = CreateManager(queue: queue);
        var hold = index.HoldNext();

        (await Upload(uploads, "late.txt", "123456")).Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        hold.Index();
        await Drained(queue);

        File.ReadAllText(Path.Combine(_root, "late.txt")).ShouldBe("123456");
        index.WritesOf("late.txt").ShouldBe(1);

        var clash = await Upload(uploads, "late.txt", "123456");
        clash.Status.ShouldBe(StatusCodes.Status409Conflict);
        clash.ConflictPath.ShouldBe("late.txt");

        (await Upload(uploads, "next.txt", "123456")).Status.ShouldBe(StatusCodes.Status507InsufficientStorage,
            "the late entry counts in the quota");
        index.WritesOf("late.txt").ShouldBe(1);
    }

    /// <summary>
    /// The queue shuts down while a batch is writing a file: the request answers 503, and the outcome of that batch,
    /// which ends during the shutdown, still reaches the upload: a failed write takes the file out.
    /// </summary>
    [Test]
    public async Task AnIndexWriteRunningAtTheShutdown_ThatFails_LeavesNoUnindexedFile()
    {
        var (queue, index) = RealQueue();
        var uploads = CreateManager(queue: queue);
        var hold = index.HoldNext();

        var upload = Upload(uploads, "late.txt", "first");
        await hold.Started;
        var disposed = Task.Run(queue.Dispose);

        (await upload).Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        hold.Busy();
        await disposed;

        File.Exists(Path.Combine(_root, "late.txt")).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(_root, IDDB.UploadsFolderName), "*", SearchOption.AllDirectories)
            .ShouldBeEmpty();
    }

    [Test]
    public async Task AFileOfABundleWhoseIndexIsBusy_IsTakenOutAndTheOthersStay()
    {
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                ticket?.End();
                return items.Select(i => i.Path == "busy.txt"
                    ? new IndexOutcome(null, new DdbBusyException("busy"))
                    : new IndexOutcome(new Entry { Path = i.Path, Hash = i.Hint?.Sha256, Type = EntryType.Generic }, null)).ToArray();
            });
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var results = await uploads.CommitAsync(ctx, await Stream(uploads, ctx, "ok.txt", "busy.txt"));

        results[0].Status.ShouldBe(StatusCodes.Status201Created);
        results[1].Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        File.Exists(Path.Combine(_root, "ok.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "busy.txt")).ShouldBeFalse();
    }

    /// <summary>A file that replaced another one cannot be taken out: the old content is gone and its name is still indexed.</summary>
    [Test]
    public async Task AnIndexWriteThatDoesNotFinish_KeepsAFileThatReplacedAnother()
    {
        File.WriteAllText(Path.Combine(_root, "doc.txt"), "old");
        IndexWriteFailsOnce(() => new TransientException("Index write did not complete within 120s"));
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);
        var file = await uploads.StreamAsync(ctx, new MemoryStream(Encoding.UTF8.GetBytes("new")));

        var results = await uploads.CommitAsync(ctx, [new StreamedPart("doc.txt", file, Overwrite: true)]);

        results.Single().Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        File.ReadAllText(Path.Combine(_root, "doc.txt")).ShouldBe("new");
    }

    /// <summary>
    /// The deadline passed while a batch was still writing the file to the index: the file stays where it is, since
    /// that batch lists it when it commits (red before: the file was taken out and the index then held an entry
    /// without its file).
    /// </summary>
    [Test]
    public async Task AnIndexWriteStillRunningAtTheDeadline_LeavesTheFileInPlace()
    {
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                ticket?.End();
                return items.Select(i => new IndexOutcome(null, new IndexWritePendingException(i.Path))).ToArray();
            });
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var results = await uploads.CommitAsync(ctx, await StreamNew(uploads, ctx, "slow.txt"));

        results.Single().Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        File.ReadAllText(Path.Combine(_root, "slow.txt")).ShouldBe("new");
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Count(f => Path.GetFileName(f) == "slow.txt").ShouldBe(1, "neither withdrawn nor quarantined");
    }

    /// <summary>
    /// The wait for the index write was canceled without the queue saying what became of the file (a canceled
    /// outcome, or the wait itself throwing): a batch may still list it, so the file stays where it is (red before:
    /// it was quarantined, and the quarantine later deleted a file the index listed).
    /// </summary>
    [Test]
    public async Task AnIndexWaitCanceledWithoutAnOutcome_LeavesTheFileInPlace([Values] bool thrown)
    {
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .Returns((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                ticket?.End();
                if (thrown)
                    throw new OperationCanceledException("Index queue is shutting down");
                return Task.FromResult<IReadOnlyList<IndexOutcome>>([.. items.Select(_ =>
                    new IndexOutcome(null, new OperationCanceledException("Index request canceled")))]);
            });
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var results = await uploads.CommitAsync(ctx, await StreamNew(uploads, ctx, "slow.txt"));

        results.Single().Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        File.ReadAllText(Path.Combine(_root, "slow.txt")).ShouldBe("new");
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Count(f => Path.GetFileName(f).EndsWith("slow.txt", StringComparison.Ordinal))
            .ShouldBe(1, "neither withdrawn nor quarantined");
    }

    /// <summary>
    /// A file whose index write is still running stays in the dataset, so its size stays in the owner's quota: the
    /// next upload that does not fit beside it is refused (red before: the reservation of the pending file was
    /// released and the next upload went over the limit).
    /// </summary>
    [Test]
    public async Task AFileStillBeingIndexed_KeepsItsSizeInTheQuota()
    {
        _limit = 10;
        var pending = true;
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? ticket, LateIndexOutcome? _, CancellationToken _) =>
            {
                ticket?.End();
                return items.Select(i => pending
                    ? new IndexOutcome(null, new IndexWritePendingException(i.Path))
                    : new IndexOutcome(new Entry { Path = i.Path, Hash = i.Hint?.Sha256, Type = EntryType.Generic }, null)).ToArray();
            });
        var uploads = CreateManager();

        using (var ctx = await uploads.BeginAsync(Org, Ds))
        {
            var results = await uploads.CommitAsync(ctx, await StreamNew(uploads, ctx, "slow.txt", "123456"));
            results.Single().Status.ShouldBe(StatusCodes.Status503ServiceUnavailable);
        }

        pending = false;
        using (var ctx = await uploads.BeginAsync(Org, Ds))
        {
            var results = await uploads.CommitAsync(ctx, await StreamNew(uploads, ctx, "next.txt", "123456"));
            results.Single().Status.ShouldBe(StatusCodes.Status507InsufficientStorage);
        }

        File.Exists(Path.Combine(_root, "slow.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "next.txt")).ShouldBeFalse();
    }

    [Test]
    public async Task HashComputedWhileStreaming_IsTheIndexHint()
    {
        var uploads = CreateManager();
        IReadOnlyList<AddItem>? seen = null;
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken _) =>
            {
                seen = items;
                return items.Select(i => new IndexOutcome(new Entry { Path = i.Path, Hash = "x" }, null)).ToArray();
            });
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var file = await uploads.StreamAsync(ctx, new MemoryStream("payload"u8.ToArray()));
        await uploads.CommitAsync(ctx, "p.bin", file);

        seen!.Single().Hint!.Sha256.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("payload"u8)));
        seen!.Single().Hint!.Size.ShouldBe(7);
    }

    [Test]
    public async Task OverQuota_IsRefusedBeforeTheFirstByte()
    {
        _used = 90;
        _limit = 100;
        var uploads = CreateManager();

        await Should.ThrowAsync<QuotaExceededException>(() => uploads.BeginAsync(Org, Ds, expectedBytes: 11));
        Directory.Exists(Path.Combine(_root, IDDB.UploadsFolderName)).ShouldBeFalse("nothing was written");
    }

    [Test]
    public async Task WithoutWriteAccess_IsRefusedBeforeTheFirstByte()
    {
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), AccessType.Write)).ReturnsAsync(false);

        await Should.ThrowAsync<ForbiddenException>(() => CreateManager().BeginAsync(Org, Ds, 10));
    }

    [Test]
    public async Task ValidatePath_RefusesABlockedDestinationBeforeStreaming()
    {
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        Should.Throw<ExtensionBlockedException>(() => uploads.ValidatePath("setup.exe"));
        // One rule (libddb's) and one 400 for every refused path; a reserved path was a 500
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath(".uploads/x.bin"))
            .Rejection.ShouldBe(EntryPathRejection.Reserved);
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath("../outside.txt"))
            .Rejection.ShouldBe(EntryPathRejection.Traversal);
        // Absolute on every OS (libddb's rule); Path.IsPathRooted accepted these on Linux
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath(@"C:\evil.txt"))
            .Rejection.ShouldBe(EntryPathRejection.Absolute);
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath(@"\\server\share\evil.txt"))
            .Rejection.ShouldBe(EntryPathRejection.Absolute);
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath("a\0.txt"))
            .Rejection.ShouldBe(EntryPathRejection.Nul);
        Should.Throw<InvalidDatasetPathException>(() => uploads.ValidatePath("sub/.ddb/x.txt"))
            .Rejection.ShouldBe(EntryPathRejection.Reserved);
        uploads.ValidatePath("photos/ok.jpg").ShouldBe("photos/ok.jpg");
        uploads.ValidatePath("./photos//ok.jpg").ShouldBe("photos/ok.jpg");
    }

    [Test]
    public async Task Receipt_AnswersARepeatedUpload_WithoutAddingItAgain()
    {
        var watched = new WatchedReceipts(_receipts);
        _receipts = watched;
        var uploads = CreateManager();
        const string id = "6f0c3b1e-4a5d-4c3e-9f0a-1b2c3d4e5f60";

        using (var ctx = await uploads.BeginAsync(Org, Ds, 10, id))
        {
            (await uploads.GetReceiptAsync(Org, Ds, id))!.State.ShouldBe(UploadReceiptState.Receiving);
            var file = await uploads.StreamAsync(ctx, new MemoryStream("one"u8.ToArray()));
            await uploads.CommitAsync(ctx, "one.txt", file);
        }

        var receipt = await uploads.GetReceiptAsync(Org, Ds, id);
        receipt!.State.ShouldBe(UploadReceiptState.Done);
        receipt.Results!.Single().Entry!.Path.ShouldBe("one.txt");
        // Past its claim, an upload writes its receipt once, with the outcome: every write of the database waits for the
        // writes of the uploads beside it (SQLite has one writer)
        watched.States.ShouldBe([UploadReceiptState.Done]);

        // The client lost the 201 (e.g. a proxy 504) and sends the same upload again
        using var again = await uploads.BeginAsync(Org, Ds, 10, id);
        again.Receipt!.Results!.Single().Entry!.Path.ShouldBe("one.txt");
        _enqueues.ShouldBe(1);
    }

    [Test]
    public async Task Receipt_UploadInProgress_IsAConflict_AndAFailureIsRecorded()
    {
        var uploads = CreateManager();
        const string id = "upload-in-progress-0001";

        using (var ctx = await uploads.BeginAsync(Org, Ds, 10, id))
        {
            await Should.ThrowAsync<ConflictException>(() => uploads.BeginAsync(Org, Ds, 10, id));

            var file = await uploads.StreamAsync(ctx, new MemoryStream("x"u8.ToArray()));
            await Should.ThrowAsync<ExtensionBlockedException>(() => uploads.CommitAsync(ctx, "bad.exe", file));
        }

        var receipt = await uploads.GetReceiptAsync(Org, Ds, id);
        receipt!.State.ShouldBe(UploadReceiptState.Failed);
        receipt.Status.ShouldBe(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task Receipt_ARequestRefusedWhileAnotherRunsTheUpload_LeavesItsReceiptAsItIs()
    {
        // The refused request must not write the receipt of the running one: a Failed receipt would answer the client
        // with 409 and let a third request take the id while the first still adds the file
        var uploads = CreateManager();
        const string id = "upload-held-elsewhere-0001";

        using (var ctx = await uploads.BeginAsync(Org, Ds, 10, id))
        {
            await Should.ThrowAsync<ConflictException>(() => uploads.BeginAsync(Org, Ds, 10, id));
            (await uploads.GetReceiptAsync(Org, Ds, id))!.State.ShouldBe(UploadReceiptState.Receiving);
            await Should.ThrowAsync<ConflictException>(() => uploads.BeginAsync(Org, Ds, 10, id));

            var file = await uploads.StreamAsync(ctx, new MemoryStream("one"u8.ToArray()));
            await uploads.CommitAsync(ctx, "one.txt", file);
        }

        (await uploads.GetReceiptAsync(Org, Ds, id))!.State.ShouldBe(UploadReceiptState.Done);
        _enqueues.ShouldBe(1);
    }

    [Test]
    public async Task Receipt_ClientThatWentAway_IsForgotten_SoTheUploadCanStartAgain()
    {
        var uploads = CreateManager();
        const string id = "aborted-upload-0001";

        using (var ctx = await uploads.BeginAsync(Org, Ds, 10, id))
            await uploads.FailAsync(ctx, new IOException("Unexpected end of request content"));

        (await uploads.GetReceiptAsync(Org, Ds, id)).ShouldBeNull();
        using var again = await uploads.BeginAsync(Org, Ds, 10, id);
        again.Receipt.ShouldBeNull();
    }

    [Test]
    public async Task Receipt_SurvivesARestartOfTheHost_SoARepeatedUploadIsNotAddedAgain()
    {
        // The receipt is a row of the registry database: a host that started again (or a cache that was emptied)
        // still answers the client that lost the 201
        const string id = "upload-before-restart-0001";
        var uploads = CreateManager();
        using (var ctx = await uploads.BeginAsync(Org, Ds, 10, id))
        {
            var file = await uploads.StreamAsync(ctx, new MemoryStream("one"u8.ToArray()));
            await uploads.CommitAsync(ctx, "one.txt", file);
        }

        _receipts = _receiptDb.Restarted();
        var restarted = CreateManager();

        (await restarted.GetReceiptAsync(Org, Ds, id))!.State.ShouldBe(UploadReceiptState.Done);
        using var again = await restarted.BeginAsync(Org, Ds, 10, id);
        again.Receipt!.Results!.Single().Entry!.Path.ShouldBe("one.txt");
        _enqueues.ShouldBe(1);
    }

    [Test]
    public async Task InvalidUploadId_IsRefused()
    {
        await Should.ThrowAsync<BadRequestException>(() => CreateManager().BeginAsync(Org, Ds, 10, "a b"));
    }

    [Test]
    public async Task DisposedContext_DeletesTempFilesThatWereNeverCommitted()
    {
        var uploads = CreateManager();
        string temp;
        using (var ctx = await uploads.BeginAsync(Org, Ds))
        {
            temp = (await uploads.StreamAsync(ctx, new MemoryStream("orphan"u8.ToArray()))).TempPath;
            File.Exists(temp).ShouldBeTrue();
        }

        File.Exists(temp).ShouldBeFalse();
    }

    // ---- resumable chunked uploads (E.5)

    private ChunkedUploadManager CreateChunks(UploadManager uploads)
    {
        var store = new ChunkStore();
        return new(uploads, store, TestUploads.Guard(new UploadQuotaLedger(TimeSpan.FromMinutes(1)), _quota.Object, store));
    }

    private static ChunkRequest Chunk(int index, string path = "big.bin") => new("big-file-0001", index, 3, 25, 10, path);

    private static MemoryStream Body(int index) => new(new byte[index == 2 ? 5 : 10]);

    [Test]
    public async Task Chunked_CommitIsIdempotent_AndCarriesTheHash()
    {
        var uploads = CreateManager();
        var chunks = CreateChunks(uploads);
        string? hinted = null;
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken _) =>
            {
                Interlocked.Increment(ref _enqueues);
                hinted = items[0].Hint!.Sha256;
                return [new IndexOutcome(new Entry { Path = items[0].Path, Hash = hinted }, null)];
            });

        foreach (var i in new[] { 2, 0, 1 })
            await chunks.WriteChunkAsync(Org, Ds, Chunk(i), Body(i));

        var entry = await chunks.CommitAsync(Org, Ds, "big-file-0001");
        entry.Path.ShouldBe("big.bin");
        hinted.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new byte[25])));
        File.ReadAllBytes(Path.Combine(_root, "big.bin")).Length.ShouldBe(25);

        // The client lost the response and commits again: same entry, not indexed twice
        (await chunks.CommitAsync(Org, Ds, "big-file-0001")).Path.ShouldBe("big.bin");
        _enqueues.ShouldBe(1);
    }

    /// <summary>
    /// The index write of a chunked commit fails for a reason that passes (the index is busy): before the deadline, or
    /// after it, once the batch that outlasted it fails. The file goes back to its upload, so the same commit made again
    /// adds it without sending a chunk again; while the batch is still writing, a commit made again is refused as one in
    /// progress (503), not as a clash with the file it holds (red before: the commit removed the upload, and the commit
    /// made again was refused with 404 "Unknown upload").
    /// </summary>
    [Test]
    public async Task Chunked_CommitWhoseIndexWriteFailsForAReasonThatPasses_CanBeMadeAgain(
        [Values] bool outlastsTheDeadline)
    {
        var (queue, index) = RealQueue();
        using var _ = queue;
        var uploads = CreateManager(queue: queue);
        var chunks = CreateChunks(uploads);
        foreach (var i in new[] { 0, 1, 2 })
            await chunks.WriteChunkAsync(Org, Ds, Chunk(i), Body(i));
        var hold = index.HoldNext();
        if (!outlastsTheDeadline)
            hold.Busy();

        var failed = await Should.ThrowAsync<TransientException>(() => chunks.CommitAsync(Org, Ds, "big-file-0001"));
        if (outlastsTheDeadline)
        {
            failed.ShouldBeOfType<IndexWritePendingException>();
            (await Should.ThrowAsync<TransientException>(() => chunks.CommitAsync(Org, Ds, "big-file-0001")))
                .Message.ShouldContain("being committed");
            hold.Busy();
        }

        await Drained(queue);
        File.Exists(Path.Combine(_root, "big.bin")).ShouldBeFalse();
        var status = await chunks.GetStatusAsync(Org, Ds, "big-file-0001");
        status.Complete.ShouldBeTrue();

        var entry = await chunks.CommitAsync(Org, Ds, "big-file-0001");

        entry.Path.ShouldBe("big.bin");
        File.ReadAllBytes(Path.Combine(_root, "big.bin")).Length.ShouldBe(25);
        index.WritesOf("big.bin").ShouldBe(1);
        await Should.ThrowAsync<NotFoundException>(() => chunks.GetStatusAsync(Org, Ds, "big-file-0001"));
    }

    // The content of the chunks of Body, as text
    private static readonly string ChunksText = new('\0', 25);

    private static async Task SendChunks(ChunkedUploadManager chunks)
    {
        foreach (var i in new[] { 0, 1, 2 })
            await chunks.WriteChunkAsync(Org, Ds, Chunk(i), Body(i));
    }

    // The receipt of an upload that is indexed late is written off the index lane, before its chunks go
    private void UploadEnded() => SpinWait.SpinUntil(() =>
        Directory.GetDirectories(Path.Combine(_root, IDDB.UploadsFolderName, "chunks")).Length == 0,
        TimeSpan.FromSeconds(30)).ShouldBeTrue("the upload has not ended");

    /// <summary>
    /// A commit that replaces a file while it has the content the client read answers 503: the index is busy, or its
    /// write outlasts the deadline and fails or succeeds after it. While the write runs, the same commit made again gets
    /// 503 with a time to wait; once it succeeded, the entry it made, with no chunk sent again (red before: 404). When it
    /// failed the new file stays in the dataset: the client that sends the file again with the old hash meets its own
    /// content, which is no conflict (red before: 409 with the hash of its own file); the content of another writer is one.
    /// </summary>
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Chunked_AReplacingCommitWithoutItsIndexWrite_CanBeMadeAgain_AndMeetsNoConflictWithItself(
        bool outlastsTheDeadline, bool isIndexedAfterIt)
    {
        var (queue, index) = RealQueue();
        using var _ = queue;
        var chunks = CreateChunks(CreateManager(queue: queue));
        var file = Path.Combine(_root, "big.bin");
        File.WriteAllText(file, "old");
        EntryOf("big.bin", "old");
        Task<EntryDto> Commit() => chunks.CommitAsync(Org, Ds, "big-file-0001", overwrite: true, Sha256("old"));
        await SendChunks(chunks);
        var hold = index.HoldNext();
        if (!outlastsTheDeadline)
            hold.Busy();

        await Should.ThrowAsync<TransientException>(Commit);
        if (outlastsTheDeadline)
        {
            (await Should.ThrowAsync<TransientException>(Commit)).RetryAfterSeconds.ShouldBe(10);
            if (isIndexedAfterIt)
                hold.Index();
            else
                hold.Busy();
        }

        await Drained(queue);
        UploadEnded();
        File.ReadAllText(file).ShouldBe(ChunksText);

        if (isIndexedAfterIt)
            (await Commit()).Path.ShouldBe("big.bin");
        else
            await Should.ThrowAsync<NotFoundException>(Commit);

        await SendChunks(chunks);
        (await Commit()).Path.ShouldBe("big.bin");
        File.ReadAllText(file).ShouldBe(ChunksText);
        index.WritesOf("big.bin").ShouldBe(isIndexedAfterIt ? 2 : 1);

        File.WriteAllText(file, "another writer");
        await SendChunks(chunks);
        (await Should.ThrowAsync<HashMismatchException>(Commit)).CurrentHash.ShouldBe(Sha256("another writer"));
        File.ReadAllText(file).ShouldBe("another writer");
    }

    // The late index write ends between the two reads of a commit made again (its receipt, then its upload): the
    // receipt is written before the upload ends, so the commit gets the entry and does not replace the receipt with a failure
    [Test]
    public async Task Chunked_ACommitMadeAgain_WhileTheLateIndexWriteEnds_GetsTheEntry()
    {
        var (queue, index) = RealQueue();
        using var _ = queue;
        var receipts = new WatchedReceipts(_receipts);
        receipts.Release.SetResult();
        _receipts = receipts;
        var chunks = CreateChunks(CreateManager(queue: queue));
        await SendChunks(chunks);
        var hold = index.HoldNext();
        await Should.ThrowAsync<IndexWritePendingException>(() => chunks.CommitAsync(Org, Ds, "big-file-0001"));
        receipts.AfterClaim = async () =>
        {
            hold.Index();
            await Drained(queue);
            UploadEnded();
        };

        (await chunks.CommitAsync(Org, Ds, "big-file-0001")).Path.ShouldBe("big.bin");

        receipts.AfterClaim = null;
        (await chunks.CommitAsync(Org, Ds, "big-file-0001")).Path.ShouldBe("big.bin");
        index.WritesOf("big.bin").ShouldBe(1);
    }

    // An upload its client cancelled while the index write was running leaves no receipt: a new upload with its id
    // would be answered from it. One that was not is done, also when the failure of its request comes after that
    [Test]
    public async Task AnUploadCompletedLate_IsDone_UnlessItWasForgotten([Values] bool forgotten)
    {
        const string id = "late-receipt-1";
        var uploads = CreateManager();
        var tracker = new Services.Uploads.UploadReceiptTracker(
            NullLogger<Services.Uploads.UploadReceiptTracker>.Instance, _receipts);
        using var ctx = await uploads.BeginAsync(Org, Ds, uploadId: id);
        if (forgotten)
            await tracker.ForgetAsync(Org, Ds, id);

        await tracker.CompleteLateAsync(ctx, [new UploadPartResultDto { Path = "late.txt" }]);

        var receipt = await tracker.GetAsync(Org, Ds, id);
        if (forgotten)
        {
            receipt.ShouldBeNull();
            return;
        }

        receipt.ShouldNotBeNull().State.ShouldBe(UploadReceiptState.Done);
        await tracker.FailAsync(ctx, new TransientException("late"));
        (await tracker.GetAsync(Org, Ds, id)).ShouldNotBeNull().Results!.Single().Path.ShouldBe("late.txt");
    }

    [Test]
    public async Task Chunked_CommitWithMissingChunks_IsAConflict_AndCanBeRetried()
    {
        var uploads = CreateManager();
        var chunks = CreateChunks(uploads);
        await chunks.WriteChunkAsync(Org, Ds, Chunk(0), Body(0));

        (await chunks.GetStatusAsync(Org, Ds, "big-file-0001")).Missing.ShouldBe([1, 2]);
        await Should.ThrowAsync<ConflictException>(() => chunks.CommitAsync(Org, Ds, "big-file-0001"));

        await chunks.WriteChunkAsync(Org, Ds, Chunk(1), Body(1));
        await chunks.WriteChunkAsync(Org, Ds, Chunk(2), Body(2));
        (await chunks.CommitAsync(Org, Ds, "big-file-0001")).Path.ShouldBe("big.bin");
    }

    [Test]
    public async Task Chunked_FirstChunkChecksQuotaAndPath_BeforeStoringAnything()
    {
        _used = 90;
        _limit = 100;
        var chunks = CreateChunks(CreateManager());

        await Should.ThrowAsync<QuotaExceededException>(() => chunks.WriteChunkAsync(Org, Ds, Chunk(0), Body(0)));
        await Should.ThrowAsync<ExtensionBlockedException>(() => chunks.WriteChunkAsync(Org, Ds, Chunk(0, "x.exe"), Body(0)));
        Directory.Exists(Path.Combine(_root, IDDB.UploadsFolderName, "chunks", "big-file-0001")).ShouldBeFalse();
    }

    // Two first chunks of two files that do not fit together, at once: the first one is held right before its session
    // is created (where it forgets an earlier receipt of its id), and the second one arrives then. The first file must
    // still count against the quota, so the second one is refused
    [Test]
    public async Task Chunked_FirstChunksOfTwoFilesAtOnce_ThatDoNotFitTogether_AdmitOnlyOne()
    {
        _limit = 40;
        var gate = new WatchedReceipts(_receipts);
        _receipts = gate;
        var chunks = CreateChunks(CreateManager());

        var first = chunks.WriteChunkAsync(Org, Ds, Chunk(0), Body(0));
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Should.ThrowAsync<QuotaExceededException>(() => chunks.WriteChunkAsync(Org, Ds,
            new ChunkRequest("other-file-0001", 0, 3, 25, 10, "other.bin"), Body(0)));

        gate.Release.SetResult();
        (await first).Received.ShouldBe([0]);
        Directory.GetDirectories(Path.Combine(_root, IDDB.UploadsFolderName, "chunks")).Length.ShouldBe(1);
    }

    /// <summary>
    /// A receipt store that records the states written (<see cref="States"/>), whose first removal waits for
    /// <see cref="Release"/> and that runs <see cref="AfterClaim"/> once a receipt is claimed.
    /// </summary>
    private sealed class WatchedReceipts(IUploadReceiptStore inner) : IUploadReceiptStore
    {
        private int _removals;

        public List<UploadReceiptState> States { get; } = [];

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RemoveAsync(UploadReceiptKey key, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _removals) == 1)
            {
                Reached.SetResult();
                await Release.Task;
            }

            await inner.RemoveAsync(key, ct);
        }

        public Func<Task>? AfterClaim { get; set; }

        public async Task<UploadReceipt?> ClaimAsync(UploadReceiptKey key, CancellationToken ct = default)
        {
            var receipt = await inner.ClaimAsync(key, ct);
            if (AfterClaim is { } then)
                await then();
            return receipt;
        }

        public Task SetAsync(UploadReceiptKey key, UploadReceiptState state, IReadOnlyList<UploadPartResultDto>? results = null,
            int? status = null, string? error = null, CancellationToken ct = default)
        {
            lock (States)
                States.Add(state);
            return inner.SetAsync(key, state, results, status, error, ct);
        }

        public Task<bool> RenewAsync(UploadReceiptKey key, CancellationToken ct = default) => inner.RenewAsync(key, ct);
        public Task<UploadReceipt?> GetAsync(UploadReceiptKey key, CancellationToken ct = default) => inner.GetAsync(key, ct);
        public Task<int> RemoveExpiredAsync(CancellationToken ct = default) => inner.RemoveExpiredAsync(ct);
    }

    // ---- names that exist (FR-UPL-03, D-040)

    [Test]
    public async Task Commit_OfAnInternalCaller_ReplacesAFileThatHoldsTheName()
    {
        // Share uploads and the .prj of a CAD file call without the flag: they keep replacing
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "old");
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var file = await uploads.StreamAsync(ctx, new MemoryStream("new"u8.ToArray()));
        (await uploads.CommitAsync(ctx, "keep.txt", file)).Path.ShouldBe("keep.txt");

        File.ReadAllText(Path.Combine(_root, "keep.txt")).ShouldBe("new");
    }

    [Test]
    public async Task Commit_WithoutOverwrite_RefusesANameThatExists_AndKeepsTheFile()
    {
        File.WriteAllText(Path.Combine(_root, "keep.txt"), "old");
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);

        var file = await uploads.StreamAsync(ctx, new MemoryStream("new"u8.ToArray()));
        var clash = await Should.ThrowAsync<NameClashException>(() => uploads.CommitAsync(ctx, "keep.txt", file, overwrite: false));

        clash.ConflictPath.ShouldBe("keep.txt");
        File.ReadAllText(Path.Combine(_root, "keep.txt")).ShouldBe("old");
        File.Exists(file.TempPath).ShouldBeFalse("the refused file leaves no temp file");
    }

    [Test]
    public async Task Bundle_TwoPartsWithOneName_WithoutOverwrite_RefusesTheSecond()
    {
        var uploads = CreateManager();
        using var ctx = await uploads.BeginAsync(Org, Ds);
        var first = await uploads.StreamAsync(ctx, new MemoryStream("1"u8.ToArray()));
        var second = await uploads.StreamAsync(ctx, new MemoryStream("2"u8.ToArray()));

        var results = await uploads.CommitAsync(ctx,
            [new StreamedPart("dup.txt", first, Overwrite: false), new StreamedPart("dup.txt", second, Overwrite: false)]);

        results[0].Status.ShouldBe(StatusCodes.Status201Created);
        results[1].Status.ShouldBe(StatusCodes.Status409Conflict);
        results[1].ConflictPath.ShouldBe("dup.txt");
        File.ReadAllText(Path.Combine(_root, "dup.txt")).ShouldBe("1");
    }

    [Test]
    public async Task Chunked_TheFirstChunkFixesOverwrite_AndARefusedCommitKeepsTheChunks()
    {
        var uploads = CreateManager();
        var chunks = CreateChunks(uploads);

        await chunks.WriteChunkAsync(Org, Ds, Chunk(0) with { Overwrite = false }, Body(0));
        // Later chunks do not change the flag (and are not refused for another one)
        await chunks.WriteChunkAsync(Org, Ds, Chunk(1), Body(1));
        await chunks.WriteChunkAsync(Org, Ds, Chunk(2) with { Overwrite = false }, Body(2));

        // Another upload writes the name before the commit
        File.WriteAllText(Path.Combine(_root, "big.bin"), "other");
        var clash = await Should.ThrowAsync<NameClashException>(() => chunks.CommitAsync(Org, Ds, "big-file-0001"));

        clash.ConflictPath.ShouldBe("big.bin");
        File.ReadAllText(Path.Combine(_root, "big.bin")).ShouldBe("other");
        (await chunks.GetStatusAsync(Org, Ds, "big-file-0001")).Complete.ShouldBeTrue("the chunks are kept");
    }

    [Test]
    public async Task Chunked_FirstChunkOfANameThatExists_IsRefusedBeforeStoringAnything()
    {
        File.WriteAllText(Path.Combine(_root, "big.bin"), "old");
        var chunks = CreateChunks(CreateManager());

        await Should.ThrowAsync<NameClashException>(() =>
            chunks.WriteChunkAsync(Org, Ds, Chunk(0) with { Overwrite = false }, Body(0)));

        Directory.Exists(Path.Combine(_root, IDDB.UploadsFolderName, "chunks", "big-file-0001")).ShouldBeFalse();
    }

    // ---- replacing only the file a client read (expectedHash)

    private static string Sha256(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The entry of `path` as libddb gives it for a file with `content`, written when the file on disk was: its time is in
    // whole seconds
    private void EntryOf(string path, string content)
    {
        var written = File.GetLastWriteTimeUtc(Path.Combine(_root, path));
        _ddb.Setup(d => d.EntryExists(path)).Returns(true);
        _ddb.Setup(d => d.GetEntry(path)).Returns(new Entry
        {
            Path = path, Hash = Sha256(content), Size = content.Length, Type = EntryType.Generic,
            ModifiedTime = written.AddTicks(-(written.Ticks % TimeSpan.TicksPerSecond))
        });
    }

    // Commits files in one request, each replacing its path only while that has the content `expected` ("": no check)
    private static async Task<IReadOnlyList<UploadPartResultDto>> Replace(UploadManager uploads, string expected,
        params (string Path, string Content)[] files)
    {
        using var ctx = await uploads.BeginAsync(Org, Ds);
        var parts = new List<StreamedPart>();
        foreach (var (path, content) in files)
            parts.Add(new StreamedPart(path,
                await uploads.StreamAsync(ctx, new MemoryStream(Encoding.UTF8.GetBytes(content))),
                ExpectedHash: expected.Length == 0 ? null : Sha256(expected)));
        return await uploads.CommitAsync(ctx, parts);
    }

    private static int[] Statuses(IReadOnlyList<UploadPartResultDto> results) => [.. results.Select(r => r.Status)];

    // An upload does not hold its paths while it waits for the index: a second overwrite of them, in another order of its
    // files, reaches the index while the write of the first one still runs, as one that names other paths does
    [Test]
    public async Task AnOverwriteOfAPathThatIsBeingIndexed_DoesNotWaitForItsIndexWrite()
    {
        var uploads = CreateManager();
        var running = new SemaphoreSlim(0);
        var release = new SemaphoreSlim(0);
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .Returns(async (DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken ct) =>
            {
                running.Release();
                await release.WaitAsync(ct);
                return items.Select(i =>
                    new IndexOutcome(new Entry { Path = i.Path, Type = EntryType.Generic }, null)).ToArray();
            });

        var first = Replace(uploads, "", ("a.txt", "1"), ("b.txt", "1"));
        (await running.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        var second = Replace(uploads, "", ("b.txt", "2"), ("a.txt", "2"));

        (await running.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue("the second upload waits for the index write");

        release.Release(2);
        Statuses(await first).ShouldBe([201, 201]);
        Statuses(await second).ShouldBe([201, 201]);
        File.ReadAllText(Path.Combine(_root, "a.txt")).ShouldBe("2");
    }

    // The file is compared once nothing else replaces it: a commit that waited for the writer of its path (the letter
    // case does not count) sees what that writer left
    [Test]
    public async Task ACommitWithAnExpectedHash_ComparesAfterTheWriterThatHoldsThePath()
    {
        var uploads = CreateManager();
        var file = Path.Combine(_root, "held.txt");
        File.WriteAllText(file, "old");
        EntryOf("held.txt", "old");

        Task<IReadOnlyList<UploadPartResultDto>> commit;
        using (await DatasetFileLocks.AcquireAsync(_dataset.InternalRef, ["HELD.txt"]))
        {
            commit = Replace(uploads, "old", ("held.txt", "mine"));
            // Only an absence can show that it waits: long enough for a commit that is not held to end
            await Should.ThrowAsync<TimeoutException>(() => commit.WaitAsync(TimeSpan.FromMilliseconds(500)));
            File.WriteAllText(file, "another writer");
        }

        Statuses(await commit.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe([StatusCodes.Status409Conflict]);
        File.ReadAllText(file).ShouldBe("another writer");
    }

    // A file that replaced another one and is not indexed, or not yet, is in place under the entry of the old content: the
    // hash of that entry is not the file's, so the commit is compared with the file itself, also when the file has the size
    // of the old one and was written in the same second
    [TestCase("not indexed")]
    [TestCase("new")]
    public async Task ACommitWithAnExpectedHash_ComparesTheFileOnDisk_WhenTheEntryDoesNotDescribeIt(string onDisk)
    {
        var uploads = CreateManager();
        var file = Path.Combine(_root, "stale.txt");
        var second = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(file, "old");
        File.SetLastWriteTimeUtc(file, second.AddMilliseconds(200));
        EntryOf("stale.txt", "old");
        File.WriteAllText(file, onDisk);
        File.SetLastWriteTimeUtc(file, second.AddMilliseconds(700));

        Statuses(await Replace(uploads, "old", ("stale.txt", "mine"))).ShouldBe([StatusCodes.Status409Conflict]);
        File.ReadAllText(file).ShouldBe(onDisk);

        Statuses(await Replace(uploads, onDisk, ("stale.txt", "mine"))).ShouldBe([StatusCodes.Status201Created]);
    }

    // Two clients save over the file they both read, at once: they meet in the check when nothing holds the path (one
    // waits there for the other), and both would pass it before either replaced the file
    [Test]
    public async Task TwoOverlappingCommitsWithOneExpectedHash_ExactlyOneReplacesTheFile()
    {
        var uploads = CreateManager();
        var file = Path.Combine(_root, "both.txt");
        var old = new string('o', 4 * 1024 * 1024);
        File.WriteAllText(file, old);
        EntryOf("both.txt", old);
        var entry = _ddb.Object.GetEntry("both.txt");
        using var meeting = new Barrier(2);
        _ddb.Setup(d => d.GetEntry("both.txt")).Returns(() =>
        {
            meeting.SignalAndWait(TimeSpan.FromMilliseconds(500));
            return entry;
        });

        Task<IReadOnlyList<UploadPartResultDto>> Save(string mine) =>
            Task.Run(() => Replace(uploads, old, ("both.txt", mine)));
        var results = await Task.WhenAll(Save("one"), Save("two"));

        results.Select(r => r.Single().Status).Order()
            .ShouldBe([StatusCodes.Status201Created, StatusCodes.Status409Conflict]);
        File.ReadAllText(file).ShouldBe(results[0].Single().Status == StatusCodes.Status201Created ? "one" : "two");
    }

    /// <summary>
    /// Another upload replaces the file while the index write of a save runs, so the index answers the save with the
    /// entry of the other file, at once or after its deadline. The answer and the stored one have the hash and the size of
    /// the file that was saved, so the next save made with them is refused and the other file stays (red before: they had
    /// the hash of the other file, and the next save replaced it).
    /// </summary>
    [Test]
    public async Task Chunked_ASaveReplacedDuringItsIndexWrite_IsAnsweredWithItsOwnHash([Values] bool late)
    {
        const string theirs = "the work of another";
        var uploads = CreateManager();
        var chunks = CreateChunks(uploads);
        File.WriteAllText(Path.Combine(_root, "big.bin"), "old");
        EntryOf("big.bin", "old");
        var enqueued = new TaskCompletionSource<LateIndexOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexed = new IndexOutcome(new Entry { Path = "big.bin", Hash = Sha256(theirs), Size = theirs.Length }, null);
        _queue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .Returns(async (DatasetKey _, IReadOnlyList<AddItem> _, UploadTicket? _, LateIndexOutcome? tell, CancellationToken _) =>
            {
                if (!enqueued.TrySetResult(tell!))
                    return [indexed];
                if (late)
                    return [new IndexOutcome(null, new IndexWritePendingException("big.bin"))];
                await replaced.Task;
                return [indexed];
            });
        Task<EntryDto> Save() => chunks.CommitAsync(Org, Ds, "big-file-0001", overwrite: true, Sha256("old"));

        await SendChunks(chunks);
        var saving = Save();
        var tellLate = await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (late)
            await Should.ThrowAsync<IndexWritePendingException>(() => saving);
        Statuses(await Replace(uploads, "", ("big.bin", theirs))).ShouldBe([StatusCodes.Status201Created]);
        replaced.SetResult();
        if (late)
        {
            tellLate(0, indexed);
            UploadEnded();
            saving = Save();
        }

        foreach (var saved in new[] { await saving, await Save() })
        {
            saved.Hash.ShouldBe(Sha256(ChunksText));
            saved.Size.ShouldBe(ChunksText.Length);
        }

        EntryOf("big.bin", theirs);
        Statuses(await Replace(uploads, ChunksText, ("big.bin", "next"))).ShouldBe([StatusCodes.Status409Conflict]);
        File.ReadAllText(Path.Combine(_root, "big.bin")).ShouldBe(theirs);
    }

    // ---- dataset lookups

    [Test]
    public async Task GetDataset_IsServedFromTheCache_UntilTheRowChanges()
    {
        var lookups = new DatasetLookupCache(new MemoryCache(new MemoryCacheOptions()), TimeSpan.FromMinutes(1));
        var counter = new QueryCounter();
        await using var db = TestDb.Create<RegistryContext>(b =>
            b.AddInterceptors(new DatasetChangeInterceptor(lookups), counter));

        await using (var seed = db.NewContext())
        {
            var org = new Organization { Slug = "acme", Name = "Acme", OwnerId = "u1", CreationDate = DateTime.UtcNow };
            seed.Organizations.Add(org);
            seed.Datasets.Add(new Dataset { Slug = "survey", InternalRef = Guid.NewGuid(), Organization = org, CreationDate = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        var context = db.NewContext();
        var utils = new DatasetResolver(context, lookups);

        counter.Reset();
        var cached = await utils.GetDatasetAsync("acme", "survey");
        cached.ShouldNotBeNull();
        cached.Slug.ShouldBe("survey");
        await utils.GetDatasetAsync("acme", "survey");
        await utils.GetDatasetAsync("acme", "survey");
        counter.Queries.ShouldBe(1);

        // A rename through EF drops the cached lookup: the old slug is gone at once
        var tracked = await utils.GetDatasetAsync("acme", "survey", withTracking: true);
        tracked.ShouldNotBeNull();
        tracked.Slug = "survey-2";
        await context.SaveChangesAsync();

        (await utils.GetDatasetAsync("acme", "survey", safe: true)).ShouldBeNull();
        (await utils.GetDatasetAsync("acme", "survey-2")).ShouldNotBeNull();
    }

    private sealed class QueryCounter : Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
    {
        public int Queries { get; private set; }
        public void Reset() => Queries = 0;

        public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData data, object entity)
        {
            if (entity is Dataset) Queries++;
            return entity;
        }
    }
}
