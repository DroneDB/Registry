using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using DdbEntry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// The job behind <c>POST /sys/rescan-videos</c>: it rescans by their paths the videos that libddb has not read or could
/// not read, a few at a time, queues the build of each video with a position right after its batch (and, when it starts
/// on a dataset, of those left without one), leaves a busy dataset and goes on after a failure. The datasets are strict
/// mocks, so any other call (a rescan by extension, a hash, an add) fails the test.
/// </summary>
[TestFixture]
public class VideoRescanServiceTests : TestBase
{
    private const string Folder = "/datasets/acme/a";
    private const string NotRead = "video-not-read";
    private const string NoTelemetry = "video-telemetry-unreadable";

    private static readonly Guid RefA = Guid.Parse("0a223495-84a0-4c15-b425-c7ef88110e75");
    private static readonly Guid RefB = Guid.Parse("1b223495-84a0-4c15-b425-c7ef88110e75");

    private RegistryContext _context = null!;
    private Mock<IDdbManager> _ddbManager = null!;
    private Mock<IDatasetActivity> _activity = null!;
    private Mock<IDatasetCacheInvalidator> _caches = null!;
    private Mock<IBackgroundJobsProcessor> _jobs = null!;
    private CapturingLogger<VideoRescanService> _log = null!;

    // The builds queued, in order: the path and whether the build is forced
    private readonly List<(string Path, bool Force)> _queued = [];

    [SetUp]
    public void SetUp()
    {
        _context = TestDb.CreateContext<RegistryContext>(context =>
        {
            context.Organizations.Add(new Organization
            {
                Slug = "acme", Name = "acme", CreationDate = DateTime.UtcNow, IsPublic = false,
                Datasets =
                [
                    new Dataset { Slug = "a", CreationDate = DateTime.UtcNow, InternalRef = RefA },
                    new Dataset { Slug = "b", CreationDate = DateTime.UtcNow, InternalRef = RefB }
                ]
            });
            context.SaveChanges();
        });
        _ddbManager = new Mock<IDdbManager>();
        _activity = new Mock<IDatasetActivity>();
        _caches = new Mock<IDatasetCacheInvalidator>();
        _log = new CapturingLogger<VideoRescanService>();
        _queued.Clear();
        _jobs = new Mock<IBackgroundJobsProcessor>();
        _jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), It.IsAny<IndexPayload>()))
            .Returns((Expression<Action<DdbJobs>> job, IndexPayload payload) =>
            {
                // DdbJobs.Build(orgSlug, internalRef, path, force, context)
                var force = ((MethodCallExpression)job.Body).Arguments[3];
                _queued.Add((payload.Path!, (bool)Expression.Lambda(force).Compile().DynamicInvoke()!));
                return "job-" + _queued.Count;
            });
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    private Task Run(string? ds = "a", CancellationToken ct = default)
    {
        var builds = TestJobs.Scheduler(_jobs.Object);
        var rebuild = new RescanRebuild(_caches.Object, _context, builds,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RescanRebuild>.Instance);
        return new VideoRescanService(new DatasetSweep(_context), _ddbManager.Object, _activity.Object, _caches.Object,
            builds, rebuild, _log).RescanAsync("acme", ds, null, ct);
    }

    /// <summary>A video of the index; <see cref="HasCover"/> null is a video libddb has not read yet.</summary>
    private sealed class Video
    {
        public required string Path { get; init; }
        public EntryType Type { get; set; } = EntryType.Video;
        public bool? HasCover { get; set; }
        public string? Warning { get; set; }
        public bool Built { get; set; }

        public DdbEntry ToEntry()
        {
            var properties = new Dictionary<string, JsonElement>();
            if (HasCover is { } hasCover)
                properties["hasCover"] = JsonSerializer.SerializeToElement(hasCover);
            if (Warning != null)
                properties["warningCode"] = JsonSerializer.SerializeToElement(Warning);
            return new DdbEntry { Path = Path, Type = Type, Hash = "h-" + Path, Properties = properties };
        }
    }

    /// <summary>A dataset of videos, what a rescan makes of them and what was rescanned.</summary>
    private sealed class Site
    {
        public required List<Video> Videos { get; init; }
        public List<string[]> Rescans { get; } = [];

        /// <summary>What reading a video again gives (by default: read, without a position).</summary>
        public Action<Video> OnRead { get; set; } = v => (v.HasCover, v.Warning) = (false, null);

        /// <summary>Runs before each rescan (to throw, or to cancel the run).</summary>
        public Action<string[]>? OnRescan { get; set; }

        /// <summary>Paths whose rescan does not succeed.</summary>
        public HashSet<string> Missing { get; } = [];

        public Video this[string path] => Videos.Single(v => v.Path == path);
    }

    private Site Attach(Guid reference, params Video[] videos)
    {
        var site = new Site { Videos = [.. videos] };
        var ddb = new Mock<IDDB>(MockBehavior.Strict);
        ddb.Setup(d => d.Find(It.IsAny<EntryQuery>())).Returns((EntryQuery query) =>
        {
            query.Types.ShouldBe([EntryType.Video, EntryType.Geovideo], ignoreOrder: true);
            return [.. site.Videos.Select(v => v.ToEntry())];
        });
        ddb.Setup(d => d.GetEntry(It.IsAny<string>())).Returns((string path) => site[path].ToEntry());
        ddb.Setup(d => d.RescanIndex(It.IsAny<RescanOptions?>())).Returns((RescanOptions? options) =>
        {
            options!.Types.ShouldBeNull();
            options.Extensions.ShouldBeNull();
            options.StopOnError.ShouldBeFalse();
            site.Rescans.Add([.. options.Paths!]);
            site.OnRescan?.Invoke([.. options.Paths!]);
            return [.. options.Paths!.Select(p =>
            {
                if (site.Missing.Contains(p))
                    return new RescanResult { Path = p, Success = false, Error = "File not found: " + p };
                site.OnRead(site[p]);
                return new RescanResult { Path = p, Hash = "h-" + p, Success = true };
            })];
        });
        ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>())).Returns((IReadOnlyList<string> paths) =>
            paths.Select(p => site[p] is { Type: EntryType.Geovideo } video
                ? TestBuilds.Build(Folder, p, video.Type, "h-" + p, video.Built ? BuildState.Complete : BuildState.None)
                : TestBuilds.NotBuildable(p)).ToArray());
        _ddbManager.Setup(m => m.Open("acme", reference)).Returns(ddb.Object);
        return site;
    }

    private static Video[] Unread(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new Video { Path = $"v{i:D2}.mp4" })];

    private static void Located(Video video) => (video.Type, video.HasCover, video.Warning) = (EntryType.Geovideo, true, null);

    private string Output => string.Join("\n", _log.Entries.Select(e => e.Message));

    private bool Said(string text) => _log.Entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    [TestCase("flight.mp4", EntryType.Video, null, null, true)]
    [TestCase("FLIGHT.MOV", EntryType.Video, null, null, true)]
    [TestCase("a/b.M4v", EntryType.Geovideo, null, null, true)]
    [TestCase("flight.mp4", EntryType.Video, false, null, false)]
    [TestCase("flight.mp4", EntryType.Geovideo, true, null, false)]
    [TestCase("flight.mp4", EntryType.Video, false, NotRead, true)]
    [TestCase("flight.mp4", EntryType.Geovideo, true, NoTelemetry, true)]
    [TestCase("flight.mp4", EntryType.Video, false, "raster-not-read", false)]
    [TestCase("flight.webm", EntryType.Video, null, null, false)]
    [TestCase("flight.avi", EntryType.Video, false, NotRead, false)]
    public async Task OnlyTheVideosThatWereNotRead_AreRescanned(string path, EntryType type, bool? hasCover,
        string? warning, bool rescanned)
    {
        var site = Attach(RefA, new Video { Path = path, Type = type, HasCover = hasCover, Warning = warning, Built = true });

        await Run();

        site.Rescans.SelectMany(r => r).ShouldBe(rescanned ? [path] : Array.Empty<string>());
    }

    [Test]
    public async Task TheBuildsOfEachBatch_AreQueuedForced_AndTheOthersWithoutABuildWhenTheDatasetStarts()
    {
        var videos = Unread(VideoRescanService.BatchSize + 2);
        var lost = new Video { Path = "lost.mp4", Type = EntryType.Geovideo, HasCover = true };
        var built = new Video { Path = "built.mp4", Type = EntryType.Geovideo, HasCover = true, Built = true };
        var site = Attach(RefA, [lost, built, .. videos]);
        site.OnRead = Located;
        var queuedBeforeTheRescans = new List<int>();
        site.OnRescan = _ => queuedBeforeTheRescans.Add(_queued.Count);

        await Run();

        site.Rescans.Select(r => r.Length).ShouldBe([VideoRescanService.BatchSize, 2]);
        queuedBeforeTheRescans.ShouldBe([1, 1 + VideoRescanService.BatchSize]);
        _queued.ShouldBe([("lost.mp4", false), .. videos.Select(v => (v.Path, true))]);
        Said($"acme/a: rescanned 7 video(s), failed 0, not read 0, queued 8 build(s), 0 not queued").ShouldBeTrue(Output);
    }

    [Test]
    public async Task AStopDuringARescan_QueuesTheBuildsOfTheBatch_AndTheNextRunReadsOnlyWhatIsLeft()
    {
        var videos = Unread(VideoRescanService.BatchSize + 2);
        var site = Attach(RefA, videos);
        // The first video stays unread (a cut recording)
        site.OnRead = v =>
        {
            if (v.Path == videos[0].Path)
                (v.HasCover, v.Warning) = (false, NotRead);
            else
                Located(v);
        };
        using var stop = new CancellationTokenSource();
        site.OnRescan = _ => stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => Run(ct: stop.Token));

        site.Rescans.ShouldHaveSingleItem();
        _queued.Select(q => q.Path).ShouldBe(videos.Take(VideoRescanService.BatchSize).Skip(1).Select(v => v.Path));
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.AtLeastOnce);
        Said("acme/a not completed: the run was stopped; 2 video(s) not rescanned").ShouldBeTrue(Output);
        Said("Video rescan completed").ShouldBeFalse(Output);

        foreach (var video in videos)
            video.Built = video.Type == EntryType.Geovideo;
        site.OnRescan = null;
        site.Rescans.Clear();
        _queued.Clear();

        await Run();

        site.Rescans.ShouldHaveSingleItem().ShouldBe(
            [videos[0].Path, .. videos.Skip(VideoRescanService.BatchSize).Select(v => v.Path)]);
        _queued.Select(q => q.Path).ShouldBe(videos.Skip(VideoRescanService.BatchSize).Select(v => v.Path));
        Said("acme/a: not read: " + videos[0].Path + ": " + NotRead).ShouldBeTrue(Output);
    }

    [Test]
    public async Task AVideoThatFails_IsReported_AndTheOthersAndTheNextDatasetGoOn()
    {
        var site = Attach(RefA, Unread(VideoRescanService.BatchSize + 1));
        site.OnRead = Located;
        site.Missing.Add("v01.mp4");
        // The whole call of a batch that holds this one throws
        site.OnRescan = paths =>
        {
            if (paths.Contains("v02.mp4"))
                throw new InvalidOperationException("cannot read");
        };
        var next = Attach(RefB, Unread(1));

        await Run(ds: null);

        site.Rescans.Select(r => r.Length).ShouldBe([5, 1, 1, 1, 1, 1, 1]);
        _queued.Select(q => q.Path).ShouldBe(["v00.mp4", "v03.mp4", "v04.mp4", "v05.mp4"]);
        Said("acme/a: failed: v01.mp4: the rescan failed: File not found").ShouldBeTrue(Output);
        Said("acme/a: failed: v02.mp4: cannot read").ShouldBeTrue(Output);
        next.Rescans.ShouldHaveSingleItem();
        Said("2/2 datasets, rescanned 5 video(s), failed 2").ShouldBeTrue(Output);
    }

    [Test]
    public async Task ADatasetWhoseOnlyRescanThrows_StillHasItsCachesRenewed()
    {
        var site = Attach(RefA, Unread(1));
        site.OnRescan = _ => throw new IOException("half written");

        await Run();

        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
    }

    [Test]
    public async Task ABusyDataset_IsLeftAndReported_BeforeItIsOpenedOrBetweenBatches()
    {
        var site = Attach(RefA, Unread(VideoRescanService.BatchSize + 2));
        _activity.SetupSequence(a => a.GetAsync("acme", "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetBusy?)null)
            .ReturnsAsync(new DatasetBusy(DatasetActivity.Rescanning, "task-2", 10));
        _activity.Setup(a => a.GetAsync("acme", "b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatasetBusy(DatasetActivity.Importing, "task-1", null));

        await Run(ds: null);

        site.Rescans.ShouldHaveSingleItem();
        _ddbManager.Verify(m => m.Open("acme", RefB), Times.Never);
        Said("acme/a not completed: the dataset is rescanning (task task-2); 2 video(s) not rescanned")
            .ShouldBeTrue(Output);
        Said("acme/b not completed: the dataset is importing (task task-1); no video was rescanned")
            .ShouldBeTrue(Output);
        Said("2 dataset(s) not completed").ShouldBeTrue(Output);
    }
}
