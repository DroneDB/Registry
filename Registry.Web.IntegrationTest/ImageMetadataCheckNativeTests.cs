using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Castle.DynamicProxy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The job behind <c>POST /sys/check-image-metadata</c> on the real libddb, the real <see cref="DdbManager"/> and
/// a datasets folder given as a relative path (the default configuration is <c>./datasets</c>): the photos are indexed
/// intact and their files then replaced, so that their entries are the old ones, with no warning. The job has to find
/// the damaged and the unreadable ones with one native check per batch, rescan only those, and leave the index with
/// their warning codes. A spy around the real wrapper records the size of each native check and rescan.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~ImageMetadataCheckNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class ImageMetadataCheckNativeTests
{
    private const string Org = "acme";
    private const string Ds = "quarry";
    private const string DamagedCode = "xmp-damaged";
    private const string UnreadableCode = "metadata-unreadable";

    private readonly NativeDdbWrapper _native = new();
    private WrapperSpy _spy = null!;
    private IDdbWrapper _wrapper = null!;
    private string _root = null!;
    private TestDb<RegistryContext> _db = null!;
    private RegistryContext _context = null!;
    private DdbManager _manager = null!;
    private Mock<IDatasetCacheInvalidator> _caches = null!;
    private ReportLogger _log = null!;
    private Guid _ref;
    private DDB _ddb = null!;

    [SetUp]
    public void SetUp()
    {
        // Relative, as the default configuration: the folder of the dataset the job opens is relative too
        _root = "image-metadata-check-" + Guid.NewGuid().ToString("N");
        Path.IsPathRooted(_root).ShouldBeFalse();

        _spy = new WrapperSpy();
        _wrapper = new ProxyGenerator().CreateInterfaceProxyWithTarget<IDdbWrapper>(_native, _spy);
        _manager = new DdbManager(TestSettings.Options<StorageOptions>(new AppSettings { DatasetsPath = _root }),
            NullLogger<DdbManager>.Instance, _wrapper);

        _ref = Guid.NewGuid();
        _db = TestDb.CreateFile<RegistryContext>();
        _context = _db.NewContext();
        Seed.Dataset(_context, Seed.Organization(_context, Org), Ds, _ref);
        _context.SaveChanges();

        _ddb = (DDB)_manager.Get(Org, _ref);
        _caches = new Mock<IDatasetCacheInvalidator>();
        _log = new ReportLogger();
    }

    [TearDown]
    public void TearDown()
    {
        _native.ReleaseConnections(Path.GetFullPath(_root));
        _context.Dispose();
        _db.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private ImageMetadataCheckService Service()
    {
        var activity = new Mock<IDatasetActivity>();
        return new ImageMetadataCheckService(new DatasetSweep(_context), _manager, activity.Object, _caches.Object,
            _log);
    }

    private Task RunAsync() => Service().CheckAsync(null, null, null, CancellationToken.None);

    private string LocalPath(string path) => Path.Combine(_ddb.DatasetFolderPath, path);

    private void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath(path))!);
        File.WriteAllBytes(LocalPath(path), bytes);
    }

    private void Index(params string[] paths) => _ddb.AddRawBatch(paths);

    private string? WarningCode(string path) =>
        _ddb.GetEntry(path)?.Properties is { } p && p.TryGetValue("warningCode", out var code) ? code.GetString() : null;

    [Test]
    public async Task TheJob_FindsTheDamagedAndTheUnreadablePhotos_RescansOnlyThem_AndLeavesTheirWarningCodesInTheIndex()
    {
        // A folder and a file name that a URL, a shell or a naive path join gets wrong
        const string intact = "plain/intact.jpg";
        const string damaged = "flight #1 100% è/damaged photo.jpg";
        const string unreadable = "flight #1 100% è/cut #2.JPG";
        const string notAPhoto = "notes 100%.txt";

        var jpeg = PhotoFiles.Intact();
        Write(intact, PhotoFiles.WithPacket(jpeg));
        Write(damaged, PhotoFiles.WithPacket(jpeg));
        Write(unreadable, jpeg);
        Write(notAPhoto, "not a photo"u8.ToArray());
        Index(intact, damaged, unreadable, notAPhoto);

        // The files change after they were indexed: the entries are the old ones, with no warning
        Write(damaged, PhotoFiles.WithDamagedPacket(jpeg));
        Write(unreadable, PhotoFiles.Truncated(jpeg));
        foreach (var path in new[] { intact, damaged, unreadable })
            WarningCode(path).ShouldBeNull(path);

        await RunAsync();

        _log.Text.ShouldContain($"{Org}/{Ds}: checked 3 photo(s), rescanned 2, damaged 1, unreadable 1, failed 0");
        _log.Text.ShouldContain($"{Org}/{Ds}: damaged XMP metadata: {damaged}");
        _log.Text.ShouldContain($"{Org}/{Ds}: unreadable metadata: {unreadable}");
        _log.Text.ShouldContain("checked 3 photo(s), rescanned 2, damaged 1, unreadable 1, failed 0, 0 dataset(s) not completed, 0 dataset failure(s)");
        _log.Warnings.ShouldBeEmpty();

        WarningCode(damaged).ShouldBe(DamagedCode);
        WarningCode(unreadable).ShouldBe(UnreadableCode);
        WarningCode(intact).ShouldBeNull();

        // One native check of the three photos (not of the text file), one rescan of the two affected ones
        _spy.Checks.ShouldBe([3]);
        _spy.Rescans.ShouldBe([2]);
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync(Org, Ds), Times.Once);
    }

    [Test]
    public async Task TheJob_ChecksBatchesOf100_RescansOncePerBatchWithDamagedPhotos_AndAnAddBetweenTwoBatchesSucceeds()
    {
        const int count = 250;
        string Name(int i) => $"photos/IMG_{i:D4}.JPG";
        string[] damaged = [Name(3), Name(57), Name(240)];

        var jpeg = PhotoFiles.Intact();
        for (var i = 0; i < count; i++)
            Write(Name(i), jpeg);
        Index([.. Enumerable.Range(0, count).Select(Name)]);
        foreach (var path in damaged)
            Write(path, PhotoFiles.WithDamagedPacket(jpeg));

        // A file is added to the dataset while the job runs, between the first and the second batch
        const string added = "added during the job.jpg";
        _spy.BeforeCheck = call =>
        {
            if (call != 2)
                return;
            File.WriteAllBytes(LocalPath(added), jpeg);
            Should.NotThrow(() => _manager.Get(Org, _ref).AddRaw(added));
        };

        await RunAsync();

        _spy.Checks.ShouldBe([100, 100, 50]);
        _spy.Rescans.ShouldBe([2, 1]);
        _log.Text.ShouldContain($"{Org}/{Ds}: checked 250 photo(s), rescanned 3, damaged 3, unreadable 0, failed 0");
        _log.Warnings.ShouldBeEmpty();
        foreach (var path in damaged)
            WarningCode(path).ShouldBe(DamagedCode, path);
        WarningCode(Name(0)).ShouldBeNull();
        _ddb.GetEntry(added).ShouldNotBeNull();
        _caches.Verify(c => c.InvalidateAllDatasetCachesAsync(Org, Ds), Times.Once);
    }

    [Test]
    public async Task TheJob_ReportsAPhotoWhoseFileIsMissingAsFailed_AndDoesTheOthers()
    {
        const string missing = "gone/missing.jpg";
        const string damaged = "damaged.jpg";
        const string intact = "intact.jpg";

        var jpeg = PhotoFiles.Intact();
        foreach (var path in new[] { missing, damaged, intact })
            Write(path, jpeg);
        Index(missing, damaged, intact);
        Write(damaged, PhotoFiles.WithDamagedPacket(jpeg));
        File.Delete(LocalPath(missing));

        await RunAsync();

        _log.Text.ShouldContain($"{Org}/{Ds}: checked 3 photo(s), rescanned 1, damaged 1, unreadable 0, failed 1");
        _log.Warnings.Count(w => w.Contains($"failed: {missing}", StringComparison.Ordinal)).ShouldBe(1);
        _log.Warnings.Count.ShouldBe(1);
        WarningCode(damaged).ShouldBe(DamagedCode);
        WarningCode(intact).ShouldBeNull();
        _ddb.GetEntry(missing).ShouldNotBeNull("the job does not remove an entry");
    }

    /// <summary>Records the size of each native check and rescan of the job, and runs a hook before a check.</summary>
    private sealed class WrapperSpy : IInterceptor
    {
        public List<int> Checks { get; } = [];
        public List<int> Rescans { get; } = [];

        /// <summary>Runs before the n-th native check (1-based).</summary>
        public Action<int>? BeforeCheck { get; set; }

        public void Intercept(Castle.DynamicProxy.IInvocation invocation)
        {
            switch (invocation.Method.Name)
            {
                case nameof(IDdbWrapper.InfoOfFiles):
                    Checks.Add(((string[])invocation.Arguments[0]!).Length);
                    BeforeCheck?.Invoke(Checks.Count);
                    break;
                case nameof(IDdbWrapper.RescanIndex):
                    Rescans.Add(((RescanOptions)invocation.Arguments[1]!).Paths!.Count);
                    break;
            }

            invocation.Proceed();
        }
    }

    private sealed class ReportLogger : ILogger<ImageMetadataCheckService>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public string Text => string.Join("\n", _entries.Select(e => e.Message));
        public List<string> Warnings => [.. _entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _entries.Add((logLevel, formatter(state, exception)));
    }
}
