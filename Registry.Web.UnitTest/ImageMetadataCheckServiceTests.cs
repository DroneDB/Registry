using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// The job behind <c>POST /sys/check-image-metadata</c>: it checks the photos of the datasets of a scope in batches of
/// 100 with one native call each (no hash), rescans only the photos that libddb reports as damaged or unreadable, asks
/// whether the dataset is busy before every batch, invalidates the caches once per dataset, and says what it found.
/// The datasets are strict mocks, so any call other than the listing of the photos, the check and the rescan (a hash,
/// a build, an add) fails the test.
/// </summary>
[TestFixture]
public class ImageMetadataCheckServiceTests : TestBase
{
    private const string Damaged = "xmp-damaged";
    private const string Unreadable = "metadata-unreadable";

    private static readonly Guid RefA = Guid.Parse("0a223495-84a0-4c15-b425-c7ef88110e75");
    private static readonly Guid RefB = Guid.Parse("1b223495-84a0-4c15-b425-c7ef88110e75");
    private static readonly Guid RefC = Guid.Parse("2c223495-84a0-4c15-b425-c7ef88110e75");

    private RegistryContext _context = null!;
    private Mock<IDdbManager> _ddbManager = null!;
    private Mock<IDatasetActivity> _activity = null!;
    private Mock<IDatasetCacheInvalidator> _caches = null!;
    private CapturingLogger<ImageMetadataCheckService> _log = null!;
    private readonly Dictionary<Guid, Dataset> _datasets = [];

    [SetUp]
    public void SetUp()
    {
        _context = TestDb.CreateContext<RegistryContext>(context =>
        {
            context.Organizations.Add(Org("acme", ("a", RefA), ("b", RefB)));
            context.Organizations.Add(Org("other", ("c", RefC)));
            context.SaveChanges();
        });
        _ddbManager = new Mock<IDdbManager>();
        _activity = new Mock<IDatasetActivity>();
        _caches = new Mock<IDatasetCacheInvalidator>();
        _log = new CapturingLogger<ImageMetadataCheckService>();
        _datasets.Clear();
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    private static Organization Org(string slug, params (string Slug, Guid Ref)[] datasets) => new()
    {
        Slug = slug,
        Name = slug,
        CreationDate = DateTime.UtcNow,
        IsPublic = false,
        Datasets = [.. datasets.Select(d => new Dataset { Slug = d.Slug, CreationDate = DateTime.UtcNow, InternalRef = d.Ref })]
    };

    private ImageMetadataCheckService Service(ILogger<ImageMetadataCheckService>? log = null) =>
        new(new DatasetSweep(_context), _ddbManager.Object, _activity.Object, _caches.Object, log ?? _log);

    private Task Run(string? org = null, string? ds = null, CancellationToken ct = default) =>
        Service().CheckAsync(org, ds, null, ct);

    /// <summary>The log of a job whose report lines cannot be written.</summary>
    private sealed class LogWithoutReport(ILogger inner) : ILogger<ImageMetadataCheckService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains(": checked ", StringComparison.Ordinal))
                throw new IOException("no report");
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    /// <summary>What the real manager answers for a dataset without a folder or an index.</summary>
    private void Delete(string org, Guid reference) => _ddbManager.Setup(m => m.Open(org, reference))
        .Throws(new DirectoryNotFoundException($"Dataset {org}/{reference} has no index (deleted?)"));

    /// <summary>A dataset of photos, with what libddb says about each of them and what was asked of it.</summary>
    private sealed class Site
    {
        public List<string> Photos { get; init; } = [];

        /// <summary>The <c>warningCode</c> of each photo (null: none); a photo that is not here has no entry.</summary>
        public Dictionary<string, string?> Codes { get; } = new(StringComparer.Ordinal);

        public List<string[]> Checks { get; } = [];
        public List<string[]> Rescans { get; } = [];
        public List<RescanOptions> RescanOptionsSeen { get; } = [];
        public List<EntryQuery> Queries { get; } = [];

        /// <summary>Runs before each check or rescan (to throw, or to cancel the run).</summary>
        public Action<string[]>? OnCheck { get; set; }

        public Action<string[]>? OnRescan { get; set; }

        /// <summary>Paths whose rescan does not succeed.</summary>
        public HashSet<string> RescanFails { get; } = [];
    }

    private Site Photos(Guid reference, int count, string folder = "photos")
    {
        var site = new Site { Photos = [.. Enumerable.Range(0, count).Select(i => $"{folder}/IMG_{i:D4}.JPG")] };
        foreach (var photo in site.Photos)
            site.Codes[photo] = null;
        Attach(reference, site);
        return site;
    }

    private void Attach(Guid reference, Site site)
    {
        var ddb = new Mock<IDDB>(MockBehavior.Strict);
        ddb.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>())).Returns((EntryQuery q) =>
        {
            site.Queries.Add(q);
            return [.. site.Photos.Select(p => new EntrySummary { Path = p, Type = EntryType.GeoImage })];
        });
        ddb.Setup(d => d.GetFilesInfo(It.IsAny<IReadOnlyList<string>>())).Returns((IReadOnlyList<string> paths) =>
        {
            site.Checks.Add([.. paths]);
            site.OnCheck?.Invoke([.. paths]);
            return paths.Where(site.Codes.ContainsKey).ToDictionary(p => p, p => Info(p, site.Codes[p]));
        });
        ddb.Setup(d => d.RescanIndex(It.IsAny<RescanOptions?>())).Returns((RescanOptions? options) =>
        {
            site.RescanOptionsSeen.Add(options!);
            site.Rescans.Add([.. options!.Paths!]);
            site.OnRescan?.Invoke([.. options.Paths!]);
            return [.. options.Paths!.Select(p => new RescanResult
            {
                Path = p, Success = !site.RescanFails.Contains(p), Error = site.RescanFails.Contains(p) ? "bad file" : null
            })];
        });
        _ddbManager.Setup(m => m.Open(It.IsAny<string>(), reference)).Returns(ddb.Object);
    }

    private static DdbEntry Info(string path, string? code) => new()
    {
        Path = "file:///data/" + path,
        Properties = code == null ? null : new Dictionary<string, JsonElement>
        {
            ["warningCode"] = JsonSerializer.SerializeToElement(code),
            ["warning"] = JsonSerializer.SerializeToElement("a text")
        }
    };

    private string Output => string.Join("\n", _log.Entries.Select(e => e.Message));

    private bool Said(string text) => _log.Entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    [Test]
    public async Task ADatasetOf250Photos_IsCheckedIn100_100_And50_AndOnlyTheAffectedAreRescanned()
    {
        var site = Photos(RefA, 250);
        site.Codes[site.Photos[3]] = Damaged;
        site.Codes[site.Photos[99]] = Unreadable;
        site.Codes[site.Photos[240]] = Damaged;
        site.Codes[site.Photos[150]] = "raster-not-read";

        await Run("acme", "a");

        site.Checks.Select(c => c.Length).ShouldBe([100, 100, 50]);
        site.Checks.SelectMany(c => c).ShouldBe(site.Photos);
        site.Rescans.Count.ShouldBe(2);
        site.Rescans[0].ShouldBe([site.Photos[3], site.Photos[99]]);
        site.Rescans[1].ShouldBe([site.Photos[240]]);
        site.RescanOptionsSeen.ShouldAllBe(o => !o.StopOnError && o.Types == null && o.Extensions == null);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
        Said("acme/a: checked 250 photo(s), rescanned 3, damaged 2, unreadable 1, failed 0").ShouldBeTrue(Output);
    }

    [Test]
    public async Task OnlyThePhotosAreListed_NothingIsHashedBuiltOrAdded()
    {
        var site = Photos(RefA, 3);
        site.Codes[site.Photos[0]] = Damaged;

        await Run("acme", "a");

        site.Queries.ShouldHaveSingleItem().Types.ShouldBe(
            [EntryType.Image, EntryType.GeoImage, EntryType.Panorama, EntryType.GeoPanorama], ignoreOrder: true);
        // The datasets are strict mocks: a hash, a build or an add would have thrown, and been reported as a failure
        Said("failed:").ShouldBeFalse(Output);
        Said("1/1 datasets").ShouldBeTrue(Output);
        Said("0 dataset failure(s)").ShouldBeTrue(Output);
    }

    [Test]
    public async Task TheDatasetIsAskedWhetherItIsBusy_BeforeEveryBatch_TheFirstIncluded()
    {
        Photos(RefA, 250);

        await Run("acme", "a");

        _activity.Verify(a => a.GetAsync("acme", "a", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [TestCase(150)]
    [TestCase(0, Description = "an import that has just started: no photo in the index yet")]
    public async Task ADatasetThatIsBusyAtTheStart_IsReportedWithoutBeingOpened_AndTheNextOneIsChecked(int photos)
    {
        var busy = Photos(RefA, photos);
        var next = Photos(RefB, 10);
        _activity.Setup(a => a.GetAsync("acme", "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DatasetBusy(DatasetActivity.Importing, "task-1", null));

        await Run("acme");

        _ddbManager.Verify(m => m.Open("acme", RefA), Times.Never);
        next.Checks.ShouldHaveSingleItem().Length.ShouldBe(10);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Never);
        Said("acme/a not completed: the dataset is " + DatasetActivity.Importing + " (task task-1); no photo was checked")
            .ShouldBeTrue(Output);
        Said("1 dataset(s) not completed").ShouldBeTrue(Output);
    }

    [Test]
    public async Task ADatasetThatBecomesBusyBetweenBatches_KeepsWhatIsDone_AndIsReported()
    {
        var site = Photos(RefA, 250);
        site.Codes[site.Photos[5]] = Damaged;
        site.Codes[site.Photos[120]] = Damaged;
        _activity.SetupSequence(a => a.GetAsync("acme", "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetBusy?)null)
            .ReturnsAsync(new DatasetBusy(DatasetActivity.Rescanning, "task-2", 10));

        await Run("acme", "a");

        site.Checks.ShouldHaveSingleItem().Length.ShouldBe(100);
        site.Rescans.ShouldHaveSingleItem().ShouldBe([site.Photos[5]]);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
        Said("not completed: the dataset is " + DatasetActivity.Rescanning).ShouldBeTrue(Output);
        Said("150 photo(s) not checked").ShouldBeTrue(Output);
    }

    [Test]
    public async Task APhotoWithoutAnEntry_IsFailed_AndTheRunContinues()
    {
        var site = Photos(RefA, 3);
        site.Codes.Remove(site.Photos[1]);
        var next = Photos(RefB, 2);

        await Run("acme");

        Said("acme/a: checked 3 photo(s), rescanned 0, damaged 0, unreadable 0, failed 1").ShouldBeTrue(Output);
        Said("acme/a: failed: " + site.Photos[1]).ShouldBeTrue(Output);
        next.Checks.ShouldHaveSingleItem();
        _log.Entries.Single(e => e.Message.Contains("failed: " + site.Photos[1])).Level.ShouldBe(LogLevel.Warning);
    }

    [Test]
    public async Task ABatchWhoseCheckThrows_IsCheckedPhotoByPhoto_AndThePhotoThatThrowsIsFailed()
    {
        var site = Photos(RefA, 150);
        site.Codes[site.Photos[1]] = Damaged;
        site.OnCheck = paths =>
        {
            if (paths.Contains(site.Photos[2]))
                throw new InvalidOperationException("cannot read");
        };

        await Run("acme", "a");

        // The first batch, then its 100 photos one by one, then the second batch of 50
        site.Checks.Count.ShouldBe(1 + 100 + 1);
        site.Checks[^1].Length.ShouldBe(50);
        site.Rescans.ShouldHaveSingleItem().ShouldBe([site.Photos[1]]);
        Said("acme/a: checked 150 photo(s), rescanned 1, damaged 1, unreadable 0, failed 1").ShouldBeTrue(Output);
        Said("acme/a: failed: " + site.Photos[2] + ": cannot read").ShouldBeTrue(Output);
    }

    [Test]
    public async Task ABatchWhoseRescanThrows_IsRescannedPhotoByPhoto_AndThePhotoThatThrowsIsFailed()
    {
        var site = Photos(RefA, 10);
        site.Codes[site.Photos[0]] = Damaged;
        site.Codes[site.Photos[1]] = Unreadable;
        site.Codes[site.Photos[2]] = Damaged;
        site.OnRescan = paths =>
        {
            if (paths.Contains(site.Photos[1]))
                throw new InvalidOperationException("rescan broke");
        };

        await Run("acme", "a");

        site.Rescans.Select(r => r.Length).ShouldBe([3, 1, 1, 1]);
        Said("acme/a: checked 10 photo(s), rescanned 2, damaged 2, unreadable 1, failed 1").ShouldBeTrue(Output);
        Said("acme/a: failed: " + site.Photos[1] + ": rescan broke").ShouldBeTrue(Output);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
    }

    [Test]
    public async Task ARescanThatDoesNotSucceed_IsFailed_NotRescanned()
    {
        var site = Photos(RefA, 2);
        site.Codes[site.Photos[0]] = Damaged;
        site.Codes[site.Photos[1]] = Damaged;
        site.RescanFails.Add(site.Photos[1]);

        await Run("acme", "a");

        Said("acme/a: checked 2 photo(s), rescanned 1, damaged 2, unreadable 0, failed 1").ShouldBeTrue(Output);
        Said("acme/a: failed: " + site.Photos[1] + ": the rescan failed: bad file").ShouldBeTrue(Output);
    }

    [Test]
    public async Task ADeletedDataset_IsReportedAsFailed_AndTheOthersAreCompleted()
    {
        Delete("acme", RefA);
        var next = Photos(RefB, 5);
        next.Codes[next.Photos[0]] = Damaged;
        var other = Photos(RefC, 5);

        await Run();

        next.Rescans.ShouldHaveSingleItem();
        other.Checks.ShouldHaveSingleItem();
        Said($"Image metadata check failed for acme/a: Dataset acme/{RefA} has no index").ShouldBeTrue(Output);
        Said("2/3 datasets").ShouldBeTrue(Output);
        Said("1 dataset failure(s)").ShouldBeTrue(Output);
        // Get would bring the folder of the deleted dataset back
        _ddbManager.Verify(m => m.Get(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    [TestCase(0)]
    [TestCase(1)]
    public async Task ADatasetDeletedBetweenBatches_FailsOnce_AndTheCachesAreInvalidatedIfAPhotoWasRescanned(int damaged)
    {
        var site = Photos(RefA, 250);
        foreach (var photo in site.Photos.Take(damaged))
            site.Codes[photo] = Damaged;
        site.OnCheck = _ => Delete("acme", RefA);
        var next = Photos(RefB, 5);

        await Run("acme");

        site.Checks.ShouldHaveSingleItem();
        next.Checks.ShouldHaveSingleItem();
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Exactly(damaged));
        Said($"acme/a: checked 100 photo(s), rescanned {damaged}, damaged {damaged}, unreadable 0, failed 0")
            .ShouldBeTrue(Output);
        Said($"Image metadata check failed for acme/a: Dataset acme/{RefA} has no index").ShouldBeTrue(Output);
        Said("1 dataset failure(s)").ShouldBeTrue(Output);
    }

    [Test]
    public async Task TheCachesAreInvalidatedOncePerDataset_NotForADatasetWithoutAffectedPhotos()
    {
        var damaged = Photos(RefA, 250);
        damaged.Codes[damaged.Photos[1]] = Damaged;
        damaged.Codes[damaged.Photos[101]] = Damaged;
        damaged.Codes[damaged.Photos[201]] = Damaged;
        Photos(RefB, 250);

        await Run("acme");

        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "b"), Times.Never);
    }

    [Test]
    public async Task AStopDuringARescan_ReachesTheCaller_NoNextBatchStarts_TheCachesAreInvalidated_AndNothingSaysItCompleted()
    {
        using var stop = new CancellationTokenSource();
        var site = Photos(RefA, 250);
        site.Codes[site.Photos[1]] = Damaged;
        site.OnRescan = _ => stop.Cancel();
        var next = Photos(RefB, 5);

        await Should.ThrowAsync<OperationCanceledException>(() => Run("acme", ct: stop.Token));

        site.Checks.ShouldHaveSingleItem();
        next.Checks.ShouldBeEmpty();
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
        Said("Image metadata check completed").ShouldBeFalse(Output);
        Said("acme/a not completed: the run was stopped").ShouldBeTrue(Output);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AFailureOfTheCachesOrOfTheReport_DoesNotReplaceAStop(bool cachesFail)
    {
        using var stop = new CancellationTokenSource();
        var site = Photos(RefA, 250);
        site.Codes[site.Photos[1]] = Damaged;
        site.OnRescan = _ => stop.Cancel();
        var reportedFirst = false;
        _caches.Setup(c => c.InvalidateAllDatasetCachesAsync("acme", "a")).Returns(() =>
        {
            reportedFirst = Said("acme/a: checked");
            return cachesFail ? Task.FromException(new IOException("no cache")) : Task.CompletedTask;
        });

        await Should.ThrowAsync<OperationCanceledException>(() =>
            Service(cachesFail ? _log : new LogWithoutReport(_log)).CheckAsync("acme", "a", null, stop.Token));

        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync("acme", "a"), Times.Once);
        reportedFirst.ShouldBeFalse("the caches are invalidated before the report is written");
        Said("acme/a not completed: the run was stopped").ShouldBe(cachesFail, Output);
        Said("Image metadata check failed for").ShouldBeFalse(Output);
    }

    [Test]
    public async Task AStopAtTheEndOfTheLastDataset_IsNotRecordedAsCompleted()
    {
        using var stop = new CancellationTokenSource();
        var site = Photos(RefA, 5);
        site.Codes[site.Photos[0]] = Damaged;
        _caches.Setup(c => c.InvalidateAllDatasetCachesAsync("acme", "a")).Returns(() =>
        {
            stop.Cancel();
            return Task.CompletedTask;
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Run("acme", "a", stop.Token));

        Said("Image metadata check completed").ShouldBeFalse(Output);
    }

    [Test]
    public async Task AStopDuringTheCheck_CountsNothingOfTheBatch_AndRescansNothing()
    {
        // With a check that does not stop at an error, a stop returns fewer entries: they are not counted as failures
        using var stop = new CancellationTokenSource();
        var site = Photos(RefA, 250);
        site.Codes[site.Photos[0]] = Damaged;
        site.OnCheck = _ => stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => Run("acme", "a", stop.Token));

        site.Rescans.ShouldBeEmpty();
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Said("acme/a: checked 0 photo(s), rescanned 0, damaged 0, unreadable 0, failed 0").ShouldBeTrue(Output);
        Said("acme/a not completed: the run was stopped; 250 photo(s) not checked").ShouldBeTrue(Output);
    }

    [Test]
    public async Task AStopBeforeTheRun_ReachesTheCallerWithoutTouchingADataset()
    {
        var site = Photos(RefA, 5);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => Run(ct: stop.Token));

        site.Queries.ShouldBeEmpty();
    }

    [Test]
    public async Task TheReport_HasTheCountsAndThePathsOfTheDamagedAndUnreadablePhotos()
    {
        var site = Photos(RefA, 3);
        site.Codes[site.Photos[0]] = Damaged;
        site.Codes[site.Photos[1]] = Unreadable;

        await Run("acme", "a");

        Said("acme/a: checked 3 photo(s), rescanned 2, damaged 1, unreadable 1, failed 0").ShouldBeTrue(Output);
        Said("acme/a: damaged XMP metadata: " + site.Photos[0]).ShouldBeTrue(Output);
        Said("acme/a: unreadable metadata: " + site.Photos[1]).ShouldBeTrue(Output);
        Said("Image metadata check completed: 1/1 datasets, checked 3 photo(s), rescanned 2, damaged 1, unreadable 1, " +
             "failed 0, 0 dataset(s) not completed, 0 dataset failure(s)").ShouldBeTrue(Output);
    }

    [Test]
    public async Task ADatasetWithoutPhotos_HasNoLine_AndTheTotalsAddTheDatasets()
    {
        Photos(RefA, 0);
        var site = Photos(RefB, 2);
        site.Codes[site.Photos[0]] = Damaged;

        await Run("acme");

        Said("acme/a:").ShouldBeFalse(Output);
        Said("acme/b: checked 2 photo(s)").ShouldBeTrue(Output);
        Said("2/2 datasets, checked 2 photo(s), rescanned 1").ShouldBeTrue(Output);
    }

    [Test]
    public async Task OnlyTheDatasetsOfTheScopeAreVisited()
    {
        var a = Photos(RefA, 2);
        var b = Photos(RefB, 2);
        var c = Photos(RefC, 2);

        await Run("acme", "b");
        a.Queries.ShouldBeEmpty();
        b.Queries.ShouldHaveSingleItem();
        c.Queries.ShouldBeEmpty();

        await Run("other");
        c.Queries.ShouldHaveSingleItem();
        a.Queries.ShouldBeEmpty();

        await Run();
        a.Queries.ShouldHaveSingleItem();
        b.Queries.Count.ShouldBe(2);
        c.Queries.Count.ShouldBe(2);
    }

    [Test]
    public void TheJobDoesNotRetry()
    {
        typeof(ImageMetadataCheckService).GetCustomAttributes(typeof(Hangfire.AutomaticRetryAttribute), true)
            .Cast<Hangfire.AutomaticRetryAttribute>().Single().Attempts.ShouldBe(0);
    }
}
