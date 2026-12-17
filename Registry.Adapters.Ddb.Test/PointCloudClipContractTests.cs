using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Shouldly;
using static Registry.Adapters.Ddb.Test.LibddbNative;

namespace Registry.Adapters.Ddb.Test;

/// <summary>
/// The clip of a point cloud on the real library (<c>DDBClipPointCloud</c>): the LAZ file of the points that clip volumes
/// select, from the COPC of the build, with the typed exceptions libddb's error codes and reasons map to. The volumes are a
/// box that holds the whole cloud and a box that holds none of it, so no test needs to know where the cloud is.
/// Run: dotnet test Registry.Adapters.Ddb.Test --filter "FullyQualifiedName~PointCloudClipContractTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
[Category(TestCategories.Network)]
public class PointCloudClipContractTests : TestBase
{
    private const string BaseTestFolder = nameof(PointCloudClipContractTests);
    private const string Cloud = "point_cloud.laz";
    private static readonly string CloudUrl = TestData.Url("brighton/point_cloud.laz");

    // A cube of edge 1e9 around the origin holds every point of a cloud in any projected CRS; the other is a unit cube
    // far away from all of them
    private static readonly ClipBox Everything = new([0, 0, 0], [[1e9, 0, 0], [0, 1e9, 0], [0, 0, 1e9]]);
    private static readonly ClipBox Nowhere = new([-1e9, -1e9, -1e9], [[1, 0, 0], [0, 1, 0], [0, 0, 1]]);

    private static readonly NativeDdbWrapper Wrapper = new();
    private static readonly NativeDdbRuntime Runtime = new();

    private string _cloud = null!;
    private TestArea _area = null!;
    private string _built = null!;
    private string _unbuilt = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        UseDdbFolder();
        var (gate, message) = CheckAbi();
        if (gate != Gate.Applies)
            Assert.Fail(message);

        Runtime.RegisterProcess();
        _cloud = TestDownloadCache.GetOrDownload(CloudUrl, Path.Combine(Path.GetTempPath(), BaseTestFolder));
        _area = new TestArea(nameof(PointCloudClipContractTests));
        _built = CloudDataset("built");
        Wrapper.Build(_built, Cloud);
        _unbuilt = CloudDataset("unbuilt");
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _area.Dispose();
        TestDownloadCache.Evict(_cloud);
    }

    // A dataset with the cloud, indexed
    private string CloudDataset(string name)
    {
        var root = Path.Combine(_area.TestFolder, name);
        Directory.CreateDirectory(root);
        Wrapper.Init(root);
        File.Copy(_cloud, Path.Combine(root, Cloud));
        Wrapper.Add(root, [Path.Combine(root, Cloud)]);
        return root;
    }

    private string Output(string name = "clip.laz") => Path.Combine(_area.TestFolder, "out", Guid.NewGuid().ToString("N"), name);

    private static PointCloudClipOptions Options(string keep, ClipBox box, bool overwrite = false, long? maxBytes = null) =>
        new(keep, ClipMatch.Any, [box], overwrite, maxBytes);

    private static PointCloudClipResult Clip(string root, string output, PointCloudClipOptions options,
        Action<double, string?>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        return Wrapper.ClipPointCloud(root, Cloud, output, options, progress, ct);
    }

    [Test]
    public void TheWholeCloudInside_IsWrittenAsALaz_WithItsProgress()
    {
        var output = Output();
        var reports = new List<(double Fraction, string? Phase)>();

        var result = Clip(_built, output, Options(ClipKeep.Inside, Everything), (f, p) => reports.Add((f, p)));

        result.Points.ShouldBeGreaterThan(0);
        result.Points.ShouldBe(result.SourcePoints, "the box holds every point");
        result.Bytes.ShouldBe(new FileInfo(output).Length);
        reports.ShouldNotBeEmpty();
        reports.ShouldAllBe(r => r.Phase == "clipping" && r.Fraction >= 0 && r.Fraction <= 1);
    }

    [Test]
    public void TheClipFile_IsAPointCloudEntry_ThatIsNotACopc()
    {
        var output = Output();
        Clip(_built, output, Options(ClipKeep.Inside, Everything));
        var root = Path.GetDirectoryName(output)!;
        Wrapper.Init(root);

        Wrapper.Add(root, [output]);

        Wrapper.GetEntry(root, "clip.laz")!.Type.ShouldBe(EntryType.PointCloud);
    }

    // The sentences are libddb's: the host shows them as they are, and there is no reason code
    [TestCase(ClipKeep.Inside, false, "No point of the cloud matches the clip volumes.")]
    [TestCase(ClipKeep.Outside, false, "No point of the cloud matches the clip volumes.")]
    [TestCase(ClipKeep.Outside, true, "Every point of the cloud matches the clip volumes: nothing is left to export.")]
    public void AClipThatSelectsNothingUseful_IsInvalidArguments_WithItsSentence_AndWritesNothing(string keep,
        bool everything, string sentence)
    {
        var output = Output();

        var ex = Should.Throw<DdbInvalidArgumentsException>(() =>
            Clip(_built, output, Options(keep, everything ? Everything : Nowhere)));

        ex.Message.ShouldContain(sentence);
        ex.Reason.ShouldBeNull();
        File.Exists(output).ShouldBeFalse();
    }

    [Test]
    public void AnOutputThatExists_IsInvalidArguments_AndIsReplacedOnlyWithOverwrite()
    {
        var output = Output();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, "theirs");

        var ex = Should.Throw<DdbInvalidArgumentsException>(() => Clip(_built, output, Options(ClipKeep.Inside, Everything)));

        ex.Reason.ShouldBeNull();
        File.ReadAllText(output).ShouldBe("theirs");

        Clip(_built, output, Options(ClipKeep.Inside, Everything, overwrite: true)).Points.ShouldBeGreaterThan(0);
        new FileInfo(output).Length.ShouldBeGreaterThan(6);
    }

    [Test]
    public void ACloudThatIsNotBuilt_IsNotFound_SayingSo_AndWritesNothing()
    {
        var output = Output();

        var ex = Should.Throw<DdbNotFoundException>(() => Clip(_unbuilt, output, Options(ClipKeep.Inside, Everything)));

        ex.Message.ShouldContain("not built");
        File.Exists(output).ShouldBeFalse();
    }

    [Test]
    public void AClipLargerThanTheLimit_IsOutputTooLarge_WritesNothing_AndTheNextCallRuns()
    {
        var output = Output();

        var ex = Should.Throw<DdbInvalidArgumentsException>(() =>
            Clip(_built, output, Options(ClipKeep.Inside, Everything, maxBytes: 1)));

        ex.Reason.ShouldBe(DdbInvalidArgumentsException.Reasons.OutputTooLarge);
        File.Exists(output).ShouldBeFalse();
        Clip(_built, output, Options(ClipKeep.Inside, Everything)).Points.ShouldBeGreaterThan(0);
    }

    [Test]
    public void ACanceledToken_StopsTheCall_WritesNothing_AndTheNextCallRuns()
    {
        var output = Output();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Should.Throw<DdbCanceledException>(() => Clip(_built, output, Options(ClipKeep.Inside, Everything), ct: canceled.Token))
            .CancellationToken.ShouldBe(canceled.Token);

        File.Exists(output).ShouldBeFalse();
        Clip(_built, output, Options(ClipKeep.Inside, Everything)).Points.ShouldBeGreaterThan(0);
    }

    [Test]
    public void ACloudThatIsNotAPointCloud_IsInvalidArguments()
    {
        var root = Path.Combine(_area.TestFolder, "text");
        Directory.CreateDirectory(root);
        Wrapper.Init(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "alpha");
        Wrapper.Add(root, [Path.Combine(root, "a.txt")]);
        var output = Output();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);

        Should.Throw<DdbInvalidArgumentsException>(() => Wrapper.ClipPointCloud(root, "a.txt", output,
            Options(ClipKeep.Inside, Everything), null, CancellationToken.None));

        File.Exists(output).ShouldBeFalse();
    }
}
