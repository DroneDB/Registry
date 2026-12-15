using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The tool that downloads a clip of a point cloud as a LAZ file: what a submit refuses, how the file is named, what libddb
/// is asked, the export limit that every caller has, and what the task logs. The rules of the source and of the volumes are
/// those of <see cref="PointCloudClipToolBase{TParams}"/> and <see cref="ClipVolumes"/>, which both clip tools share: they
/// are checked here, through this tool, and not again for the other.
/// </summary>
[TestFixture]
public sealed class PointCloudClipExportToolTests
{
    private const string Volumes = """
        "keep":"inside","match":"all","boxes":[{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6]]}]
        """;

    private string _work = null!;
    private Mock<IDDB> _ddb = null!;
    private Mock<IHeavyToolExecutionContext> _ctx = null!;

    [SetUp]
    public void SetUp()
    {
        _work = Directory.CreateTempSubdirectory("clip_export_tool_").FullName;
        _ddb = new Mock<IDDB>();
        _ctx = new Mock<IHeavyToolExecutionContext>();
        _ctx.SetupGet(c => c.Ddb).Returns(_ddb.Object);
        _ctx.SetupGet(c => c.WorkDir).Returns(_work);
        ThePointCloud("scans/site.copc.laz", EntryType.PointCloud, Copc());
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_work, recursive: true);

    private sealed class Log : IProgress<HeavyToolProgress>
    {
        public List<HeavyToolProgress> Items { get; } = [];
        public void Report(HeavyToolProgress value) => Items.Add(value);
        public string[] Lines => [.. Items.Where(i => i.LogChunk != null).Select(i => i.LogChunk!)];
    }

    private static PointCloudClipExportTool Tool(long? limit = 1L << 30) => new(TestPaths.Policy,
        Microsoft.Extensions.Options.Options.Create(new DownloadOptions { MaxExportSizeBytes = limit }));

    private static BuildArtifact Copc() =>
        new() { Role = ArtifactRoles.PointCloudCopc, Path = "ept/site.copc.laz", Kind = "file" };

    // The index lists `path` as an entry of `type` whose build has `artifacts`
    private void ThePointCloud(string path, EntryType type, params BuildArtifact[] artifacts)
    {
        _ddb.Setup(d => d.GetEntry(path)).Returns(new Entry { Path = path, Type = type, Size = 10 });
        _ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>())).Returns(
            (IReadOnlyList<string> paths) =>
                [TestBuilds.Build("/data/ds", paths[0], type, "hash", BuildState.Complete, artifacts)]);
    }

    private static HeavyToolRequest Request(string? path = "scans/site.copc.laz", string? extra = null,
        string volumes = Volumes) =>
        new("pointcloud-clip-export", "1", "org", "ds", path,
            JsonDocument.Parse("{" + volumes + (extra == null ? "" : "," + extra) + "}").RootElement);

    private Task Validate(HeavyToolRequest request) => Tool().ValidateAsync(request, _ctx.Object, CancellationToken.None);

    // What libddb writes to the output path it is given
    private void LibddbWrites(string content = "laz", long points = 12, long sourcePoints = 40,
        Action<PointCloudClipOptions>? seen = null) =>
        _ddb.Setup(d => d.ClipPointCloud("scans/site.copc.laz", It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string output, PointCloudClipOptions options, Action<double, string?>? progress,
                CancellationToken _) =>
            {
                seen?.Invoke(options);
                progress?.Invoke(0.5, "clipping");
                File.WriteAllText(output, content);
                return new PointCloudClipResult { Points = points, SourcePoints = sourcePoints, Bytes = content.Length };
            });

    [Test]
    public void ItIsAReadToolThatReturnsAFile_OnTheBuildsQueue_WithNoEstimate()
    {
        var tool = Tool();
        var request = Request();

        tool.Id.ShouldBe("pointcloud-clip-export");
        tool.RequiredAccess.ShouldBe(HeavyToolPermission.Read);
        tool.SubmitAction.ShouldBeNull();
        tool.ProducesArtifact.ShouldBeTrue();
        tool.ResultExtension.ShouldBe("laz");
        tool.RunsNativeBuild.ShouldBeTrue();
        tool.AddsDatasetFiles.ShouldBeFalse();
        tool.InputPaths(request).ShouldBe(["scans/site.copc.laz"]);
        tool.Plan(request, _ctx.Object).EstimatedOutputBytes.ShouldBeNull("the size is known only while the clip is written");
    }

    [Test]
    public async Task ABuiltPointCloud_WithValidVolumes_IsAccepted_EvenWithTheSourcePathRepeatedInParams()
    {
        await Validate(Request(extra: """ "path":"./scans/site.copc.laz" """));
    }

    [TestCase(null, null)]
    [TestCase("scans/site.copc.laz", """ "path":"scans/other.laz" """)]
    public async Task ASourcePathThatIsMissingOrNotTheOneOfTheRequest_Is400AtPath(string? path, string? extra)
    {
        var ex = await Should.ThrowAsync<InvalidFieldException>(() => Validate(Request(path, extra)));

        ex.Field.ShouldBe("path");
    }

    [Test]
    public async Task VolumesThatBreakARule_Are400AtTheirMember()
    {
        var request = Request(volumes: """ "keep":"inside","boxes":[] """);

        var ex = await Should.ThrowAsync<InvalidFieldException>(() => Validate(request));

        ex.Field.ShouldBe("boxes");
    }

    [Test]
    public async Task APathThatIsNotInTheDataset_Is404()
    {
        _ddb.Setup(d => d.GetEntry("scans/none.laz")).Returns((Entry?)null);

        await Should.ThrowAsync<NotFoundException>(() => Validate(Request("scans/none.laz")));
    }

    [Test]
    public async Task AnEntryThatIsNotAPointCloud_Is400_NotAFieldError()
    {
        ThePointCloud("scans/site.copc.laz", EntryType.GeoRaster, Copc());

        var ex = await Should.ThrowAsync<BadRequestException>(() => Validate(Request()));

        ex.ShouldNotBeOfType<InvalidFieldException>();
        ex.Message.ShouldBe("'scans/site.copc.laz' is not a point cloud.");
    }

    // The clip reads the COPC: a cloud without one is not built (yet), whatever else its build lists. A legacy EPT build,
    // listed only while the COPC is missing, is never a source
    [Test]
    public async Task APointCloudWithoutItsCopc_Is404([Values] bool legacyEpt)
    {
        ThePointCloud("scans/site.copc.laz", EntryType.PointCloud, legacyEpt
            ? new[] { new BuildArtifact { Role = ArtifactRoles.PointCloudEpt, Path = "ept/ept.json", Legacy = true, FallbackFor = ArtifactRoles.PointCloudCopc } }
            : Array.Empty<BuildArtifact>());

        var ex = await Should.ThrowAsync<NotFoundException>(() => Validate(Request()));

        ex.Message.ShouldContain("not built");
    }

    [TestCase(null, "site_clip.laz")]
    [TestCase("", "site_clip.laz")]
    [TestCase("a", "a.laz")]
    [TestCase("a.laz", "a.laz")]
    [TestCase("a.LAZ", "a.LAZ")]
    [TestCase("a.copc.laz", "a.laz")]
    [TestCase("a.copc", "a.laz")]
    [TestCase("../../etc/b.COPC.LAZ", "b.laz")]
    [TestCase(".copc.laz", "site_clip.laz")]
    public void TheFile_IsNamedAfterTheRequest_NeverAsACopc(string? fileName, string expected)
    {
        var extra = fileName == null ? null : $$""" "fileName":"{{fileName}}" """;

        Tool().Plan(Request(extra: extra), _ctx.Object).DefaultFileName.ShouldBe(expected);
    }

    [Test]
    public void TheFileOfAPlainLaz_IsNamedAfterItsStem()
    {
        Tool().Plan(Request("scans/site.las"), _ctx.Object).DefaultFileName.ShouldBe("site_clip.laz");
    }

    [Test]
    public async Task ItWritesTheClipToTheWorkFolder_AsAFile_AndLogsWhatItDid()
    {
        PointCloudClipOptions? received = null;
        LibddbWrites(points: 12, sourcePoints: 40, seen: o => received = o);
        var log = new Log();

        var artifact = (await Tool().ExecuteAsync(Request(extra: """ "fileName":"mine" """), _ctx.Object, log,
            CancellationToken.None))!;

        artifact.FileName.ShouldBe("mine.laz");
        artifact.RelativePath.ShouldBe("mine.laz");
        artifact.ContentType.ShouldBe("application/vnd.laszip");
        artifact.SizeBytes.ShouldBe(3);
        artifact.Sha256.ShouldBe(await FileHash.Sha256Async(Path.Combine(_work, "mine.laz"), CancellationToken.None));
        received.ShouldNotBeNull();
        received.Keep.ShouldBe("inside");
        received.Match.ShouldBe("all");
        received.Boxes.ShouldHaveSingleItem().Center.ShouldBe([1.5, 2, 3]);
        received.Overwrite.ShouldBeTrue("the work folder is the task's own: a retry replaces what an attempt left");
        log.Lines.ShouldContain("Clipping 'scans/site.copc.laz': keep inside, match all, 1 box(es)");
        log.Lines.ShouldContain("12 point(s) written, 40 point(s) read");
        log.Lines.ShouldAllBe(l => !l.Contains(_work), "a message has no path of the server");
        log.Items.ShouldContain(i => i.Phase == "clipping" && i.Fraction == 0.5);
    }

    // Every caller has the limit of an export, whoever submitted: it is a setting of the server, and the task has no caller
    [TestCase(1L << 30, 1L << 30)]
    [TestCase(5L, 5L)]
    [TestCase(null, null)]
    public async Task TheExportLimit_IsGivenToLibddb_AsTheLimitOfTheFile(long? limit, long? expected)
    {
        PointCloudClipOptions? received = null;
        LibddbWrites(seen: o => received = o);

        await Tool(limit).ExecuteAsync(Request(), _ctx.Object, new Log(), CancellationToken.None);

        received!.MaxBytes.ShouldBe(expected);
    }

    [Test]
    public async Task AClipLargerThanTheLimit_FailsTheTask_WithTheSentenceOfTheLimit()
    {
        _ddb.Setup(d => d.ClipPointCloud(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), It.IsAny<CancellationToken>()))
            .Throws(new DdbInvalidArgumentsException("native words, with /srv/data/x.laz",
                DdbInvalidArgumentsException.Reasons.OutputTooLarge));

        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            Tool(1L << 30).ExecuteAsync(Request(), _ctx.Object, new Log(), CancellationToken.None));

        ex.Message.ShouldBe("The clipped points are more than the 1 GB export limit. " +
                            "Use smaller clip volumes, or download the original file.");
        ex.InnerException.ShouldBeNull("the cause shown to a reader is the innermost message");
        Directory.GetFileSystemEntries(_work).ShouldBeEmpty();
    }

    // "No point of the cloud matches the clip volumes." and the like: libddb's own sentence is the failure, unchanged
    [Test]
    public async Task AnyOtherRefusalOfLibddb_IsTheFailureOfTheTask_AsItIs()
    {
        var refusal = new DdbInvalidArgumentsException("No point of the cloud matches the clip volumes.");
        _ddb.Setup(d => d.ClipPointCloud(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), It.IsAny<CancellationToken>()))
            .Throws(refusal);

        var ex = await Should.ThrowAsync<DdbInvalidArgumentsException>(() =>
            Tool().ExecuteAsync(Request(), _ctx.Object, new Log(), CancellationToken.None));

        ex.ShouldBeSameAs(refusal);
    }

    [Test]
    public async Task ATaskThatIsCancelled_LeavesNoArtifact_AndPassesItsTokenToLibddb()
    {
        using var cts = new CancellationTokenSource();
        _ddb.Setup(d => d.ClipPointCloud(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), cts.Token))
            .Throws(new DdbCanceledException("canceled"));

        await Should.ThrowAsync<OperationCanceledException>(() =>
            Tool().ExecuteAsync(Request(), _ctx.Object, new Log(), cts.Token));

        Directory.GetFileSystemEntries(_work).ShouldBeEmpty();
    }
}
