using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Shouldly;
using static Registry.Adapters.Ddb.Test.LibddbNative;

namespace Registry.Adapters.Ddb.Test;

/// <summary>
/// The call envelope hands the current <see cref="DdbCancellation"/> to libddb as a cancel
/// token, for the exports that <c>DDBGetCapabilities().cancellable</c> lists, on the real library. A canceled
/// token stops the call with <c>DDBERR_CANCELED</c> (<see cref="DdbCanceledException"/>, an
/// <see cref="OperationCanceledException"/> carrying the managed token), for that call only: the next call on
/// the same thread runs. No delays: the mid-call case cancels from the export's own progress report, after
/// which libddb checks the token before it goes on.
/// Run: dotnet test Registry.Adapters.Ddb.Test --filter "FullyQualifiedName~NativeCancellationTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
[Category(TestCategories.Network)]
public class NativeCancellationTests : TestBase
{
    private const string BaseTestFolder = nameof(NativeCancellationTests);
    private const string CanceledByToken = "Canceled by the cancel token";
    private static readonly string GeoRasterUrl = TestData.Url("testdata/raster/byte.tif");

    private static readonly NativeDdbWrapper Wrapper = new();
    private static readonly NativeDdbRuntime Runtime = new();

    private string _geoRaster = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        UseDdbFolder();
        var (gate, message) = CheckAbi();
        if (gate != Gate.Applies)
            Assert.Fail(message);

        Runtime.RegisterProcess();
        _geoRaster = TestDownloadCache.GetOrDownload(GeoRasterUrl, Path.Combine(Path.GetTempPath(), BaseTestFolder));
    }

    [OneTimeTearDown]
    public void DeleteDownloads() => TestDownloadCache.Evict(_geoRaster);

    [Test]
    public void Capabilities_ListTheExportsTheEnvelopeCancels()
    {
        var capabilities = DdbAbi.Verify();

        foreach (var export in new[]
                 {
                     nameof(NativeDdb.DDBBuild), nameof(NativeDdb.DDBBuildEx), nameof(NativeDdb.DDBExportRaster), nameof(NativeDdb.DDBExportRaster2),
                     nameof(NativeDdb.DDBGenerateMemoryThumbnail), nameof(NativeDdb.DDBGenerateMemoryThumbnailEx),
                     nameof(NativeDdb.DDBMemoryTileEx3), nameof(NativeDdb.DDBMemoryTileFmt),
                     nameof(NativeDdb.DDBRenderRasterIndexEx), nameof(NativeDdb.DDBRenderRasterRegionEx2),
                     nameof(NativeDdb.DDBExportSplatSpz), nameof(NativeDdb.DDBExportSplatTrainingData),
                     nameof(NativeDdb.DDBClipPointCloud)
                 })
            capabilities.IsCancellable(export).ShouldBeTrue(export);

        capabilities.IsCancellable(nameof(NativeDdb.DDBGetRasterInfo)).ShouldBeFalse();
    }

    [Test]
    public void PreCanceledToken_StopsACancellableExport_ForThatCallOnly()
    {
        using var area = new TestArea(nameof(PreCanceledToken_StopsACancellableExport_ForThatCallOnly));
        var raster = Path.Combine(CreateDataset(Wrapper, area, "dataset", _geoRaster), GeoRasterName);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        using (DdbCancellation.Enter(canceled.Token))
        {
            var ex = Should.Throw<DdbCanceledException>(() => Wrapper.GenerateThumbnail(raster, 64));
            ex.ShouldBeAssignableTo<OperationCanceledException>();
            ex.CancellationToken.ShouldBe(canceled.Token);
            ex.Message.ShouldContain(CanceledByToken);

            // An export libddb does not list as cancellable gets no token: it runs
            Wrapper.GetRasterInfo(raster).ShouldNotBeNullOrWhiteSpace();
        }

        // Same thread, outside the scope: the canceled call took its token with it
        Wrapper.GenerateThumbnail(raster, 64).ShouldNotBeEmpty();
    }

    [Test]
    public void CanceledToken_StopsDDBBuild_AndTheNextBuildRuns()
    {
        using var area = new TestArea(nameof(CanceledToken_StopsDDBBuild_AndTheNextBuildRuns));
        var root = CreateDataset(Wrapper, area, "dataset", _geoRaster);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        using (DdbCancellation.Enter(canceled.Token))
            Should.Throw<DdbCanceledException>(() => Wrapper.Build(root, GeoRasterName, force: true))
                .Message.ShouldContain(CanceledByToken);

        Wrapper.GetBuildArtifacts(root, [GeoRasterName]).ShouldHaveSingleItem().Build!.State
            .ShouldNotBe(BuildState.Complete, "a canceled build leaves no artifact");

        Wrapper.Build(root, GeoRasterName, force: true);
        Wrapper.GetBuildArtifacts(root, [GeoRasterName]).ShouldHaveSingleItem().Build!.State
            .ShouldBe(BuildState.Complete);
    }

    [Test]
    public void CanceledToken_StopsDDBBuildEx_AndTheNextCappedBuildRuns()
    {
        using var area = new TestArea(nameof(CanceledToken_StopsDDBBuildEx_AndTheNextCappedBuildRuns));
        var root = CreateDataset(Wrapper, area, "dataset", _geoRaster);
        var capped = BuildOptions.Capped(2);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        using (DdbCancellation.Enter(canceled.Token))
            Should.Throw<DdbCanceledException>(() => Wrapper.Build(root, GeoRasterName, force: true, options: capped))
                .Message.ShouldContain(CanceledByToken);

        Wrapper.GetBuildArtifacts(root, [GeoRasterName]).ShouldHaveSingleItem().Build!.State
            .ShouldNotBe(BuildState.Complete, "a canceled build leaves no artifact");

        Wrapper.Build(root, GeoRasterName, force: true, options: capped);
        Wrapper.GetBuildArtifacts(root, [GeoRasterName]).ShouldHaveSingleItem().Build!.State
            .ShouldBe(BuildState.Complete);
    }

    [Test]
    public void TokenCanceledWhileTheCallRuns_StopsItAtItsNextCheckpoint()
    {
        using var area = new TestArea(nameof(TokenCanceledWhileTheCallRuns_StopsItAtItsNextCheckpoint));
        var raster = Path.Combine(CreateDataset(Wrapper, area, "dataset", _geoRaster), GeoRasterName);
        var output = Path.Combine(area.TestFolder, "export.tif");
        using var request = new CancellationTokenSource();
        var reports = 0;

        using (DdbCancellation.Enter(request.Token))
        {
            // The export's own token is none, so its progress callback never asks it to stop: the first report
            // cancels the request's token (DDBCancel from inside the call), and libddb checks it right after
            var ex = Should.Throw<DdbCanceledException>(() => Wrapper.ExportRaster(raster, output, null, null, null,
                null, null, null, 0, (_, _) =>
                {
                    reports++;
                    request.Cancel();
                }, CancellationToken.None));

            ex.Message.ShouldContain(CanceledByToken);
            ex.CancellationToken.ShouldBe(request.Token);
        }

        reports.ShouldBe(1, "the export stopped at the checkpoint after the first report");
        File.Exists(output).ShouldBeFalse("a canceled export deletes its partial output");
    }

    [Test]
    public void LiveToken_TheCallKeepsItsOperationId()
    {
        using var area = new TestArea(nameof(LiveToken_TheCallKeepsItsOperationId));
        var notARaster = UnreadableRaster.Create(area.TestFolder);
        var sink = new OperationSink(notARaster);
        using var live = new CancellationTokenSource();

        Runtime.SetLogSink(sink, UnreadableRaster.LogLevel);
        try
        {
            // Creating a native token is an operation call, which resets the thread's operation id: the
            // envelope creates it before it sets the id, so the export still logs with it
            using (DdbOperation.Enter(4242))
            using (DdbCancellation.Enter(live.Token))
                Should.Throw<DdbException>(() => Wrapper.GenerateThumbnail(notARaster, 64));

            sink.Records.ShouldNotBeEmpty();
            sink.Records.ShouldAllBe(id => id == 4242UL);
        }
        finally
        {
            Runtime.SetLogSink(null, DdbLogLevel.Info);
        }
    }

    // The operation ids of the records about the unreadable file
    private sealed class OperationSink(string file) : IDdbLogSink
    {
        public ConcurrentQueue<ulong> Records { get; } = new();

        public void Write(DdbLogLevel level, string message, string source, ulong operationId)
        {
            if (UnreadableRaster.IsAbout(message, file))
                Records.Enqueue(operationId);
        }
    }
}
