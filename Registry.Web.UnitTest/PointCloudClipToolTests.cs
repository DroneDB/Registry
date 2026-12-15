using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The tool that saves a clip of a point cloud as a file of the dataset: it declares its source and its output, refuses an
/// output that is not a plain <c>.laz</c> or that exists (409), records what it creates before libddb writes it, limits the
/// clip file to what the owner can still store (read when it starts to write, with the size of the file it replaces), and
/// leaves nothing behind when it fails or is cancelled. The rules it shares with the download (the source, the volumes) are
/// those of <see cref="PointCloudClipExportToolTests"/> and <see cref="ClipVolumesTests"/>.
/// </summary>
[TestFixture]
public class PointCloudClipToolTests
{
    private const string Volumes = """
        "keep":"outside","boxes":[{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6]]}]
        """;

    private const string ClipCall = "clip clips/a_clip.laz";

    private OutputToolHarness _h = null!;
    private List<IndexPayload> _builds = null!;
    private PointCloudClipTool _tool = null!;
    private PointCloudClipOptions? _options;

    [SetUp]
    public void SetUp()
    {
        _h = new OutputToolHarness();
        _builds = [];
        _options = null;
        _h.File("scans/site.laz", type: EntryType.PointCloud);
        _h.Ddb.Setup(d => d.ClipPointCloud("scans/site.laz", It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), It.IsAny<CancellationToken>()))
            .Returns(Clip());
        _h.Ddb.Setup(d => d.AddRawBatch(It.IsAny<IReadOnlyList<string>>())).Returns((IReadOnlyList<string> paths) =>
        {
            foreach (var p in paths) _h.Calls.Add("index " + p);
            return [.. paths.Select(p => new Entry { Path = p, Hash = "h-" + p, Type = EntryType.PointCloud })];
        });
        // The source is built; what the task adds is buildable, and its build is queued
        _h.Ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>())).Returns(
            (IReadOnlyList<string> paths) => [.. paths.Select(p => p == "scans/site.laz"
                ? TestBuilds.Build(_h.Folder, p, EntryType.PointCloud, "h-" + p, BuildState.Complete,
                    new BuildArtifact { Role = ArtifactRoles.PointCloudCopc, Path = "ept/site.copc.laz", Kind = "file" })
                : TestBuilds.Build(_h.Folder, p, EntryType.PointCloud, "h-" + p, BuildState.None))]);
        var jobs = new Mock<IBackgroundJobsProcessor>();
        jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Action<DdbJobs>>, IndexPayload>((_, meta) =>
            {
                _h.Calls.Add("build " + meta.Path);
                _builds.Add(meta);
            })
            .Returns("build-job");
        _h.Ctx.SetupGet(c => c.BuildQueue).Returns(TestJobs.Scheduler(jobs.Object));
        _tool = new PointCloudClipTool(TestPaths.Policy, TestJobs.FileIndexer(), new Registry.Adapters.FileSystem());
    }

    [TearDown]
    public void TearDown() => _h.Dispose();

    // What libddb does with the output it is given: it writes the clip file
    private Func<string, string, PointCloudClipOptions, Action<double, string?>?, CancellationToken, PointCloudClipResult> Clip() =>
        (_, output, options, _, _) =>
        {
            const string content = "clipped";
            _options = options;
            RecordClip(output, options);
            File.WriteAllText(output, content);
            return new PointCloudClipResult { Points = 3, SourcePoints = 9, Bytes = content.Length };
        };

    // The call libddb was given, with the output relative to the dataset
    private void RecordClip(string output, PointCloudClipOptions options) =>
        _h.Calls.Add($"clip {Path.GetRelativePath(_h.Folder, output).Replace('\\', '/')}" + (options.Overwrite ? " (replace)" : ""));

    private void LibddbFailsWith(Exception failure) =>
        _h.Ddb.Setup(d => d.ClipPointCloud("scans/site.laz", It.IsAny<string>(), It.IsAny<PointCloudClipOptions>(),
                It.IsAny<Action<double, string?>?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string output, PointCloudClipOptions options, Action<double, string?>? _, CancellationToken _) =>
                RecordClip(output, options))
            .Throws(failure);

    private static HeavyToolRequest Request(string output = "clips/a_clip.laz", bool? overwrite = null,
        string source = "scans/site.laz") =>
        RawRequest(source, $$"""{{{Volumes}},"output":{{JsonSerializer.Serialize(output)}}{{(overwrite is { } o ? $",\"overwrite\":{(o ? "true" : "false")}" : "")}}""" + "}");

    private static HeavyToolRequest RawRequest(string? path, string paramsJson) =>
        new("pointcloud-clip", "1", "org", "ds", path, JsonDocument.Parse(paramsJson).RootElement);

    private Task Validate(HeavyToolRequest request) => _tool.ValidateAsync(request, _h.Ctx.Object, CancellationToken.None);

    private Task<HeavyToolArtifact?> Execute(HeavyToolRequest request, CancellationToken ct = default) =>
        _tool.ExecuteAsync(request, _h.Ctx.Object, new Progress<HeavyToolProgress>(), ct);

    [Test]
    public void ItDeclaresItsSourceItsOutputAndItsLabel_AsAnUploadThatAddsDatasetFiles()
    {
        var request = Request("./clips/a_clip.laz", source: "./scans/site.laz");

        _tool.Id.ShouldBe("pointcloud-clip");
        _tool.InputPaths(request).ShouldBe(["scans/site.laz"]);
        _tool.OutputPaths(request).ShouldBe(["clips/a_clip.laz"]);
        _tool.Label(request).ShouldBe("→ clips/a_clip.laz");
        _tool.RequiredAccess.ShouldBe(HeavyToolPermission.Write);
        _tool.SubmitAction.ShouldBe(PermissionMatrix.EntryUpload);
        _tool.AddsDatasetFiles.ShouldBeTrue("the storage quota gate and the write record apply");
        _tool.ProducesArtifact.ShouldBeFalse();
        _tool.RunsNativeBuild.ShouldBeTrue();
        _tool.Plan(request, _h.Ctx.Object).EstimatedOutputBytes.ShouldBeNull("the size is known only while the clip is written");
    }

    // The runner checks it before the validation: the clip never replaces its own source, with overwrite or without
    [Test]
    public void TheSourceAsTheOutput_IsRefused_WithAndWithoutOverwrite([Values] bool overwrite)
    {
        var request = Request("Scans/Site.laz", overwrite);

        var declared = HeavyToolPaths.Declared(_tool, request);

        Should.Throw<BadRequestException>(() => HeavyToolPaths.EnsureOutputsAreNotInputs(declared.Inputs, declared.Outputs))
            .StatusCode.ShouldBe(400);
    }

    [TestCase("")]
    [TestCase("clips/a_clip.tif")]
    [TestCase("clips/a_clip")]
    [TestCase("clips/a_clip.copc.laz")]
    [TestCase("clips/A_CLIP.COPC.LAZ")]
    [TestCase("../a_clip.laz")]
    [TestCase("/etc/a_clip.laz")]
    [TestCase(".uploads/a_clip.laz")]
    [TestCase("clips/.ddb/a_clip.laz")]
    public async Task AnOutputThatIsNotAPlainLazFileInTheDataset_Is400AtOutput(string output)
    {
        var ex = await Should.ThrowAsync<InvalidFieldException>(() => Validate(Request(output)));

        ex.Field.ShouldBe("output");
    }

    [Test]
    public async Task NoOutput_Is400AtOutput()
    {
        var ex = await Should.ThrowAsync<InvalidFieldException>(() =>
            Validate(RawRequest("scans/site.laz", "{" + Volumes + "}")));

        ex.Field.ShouldBe("output");
    }

    [Test]
    public async Task AnExistingOutput_WithoutOverwrite_Is409WithItsPath_AndIsLeftIntact()
    {
        _h.File("clips/A_Clip.laz", type: EntryType.PointCloud);

        var ex = await Should.ThrowAsync<NameClashException>(() => Validate(Request()));
        await Should.ThrowAsync<NameClashException>(() => Execute(Request()));

        ex.ConflictPath.ShouldBe("clips/A_Clip.laz", "a name that differs only in letter case is the existing file");
        File.ReadAllText(_h.Local("clips/A_Clip.laz")).ShouldBe("original");
        _h.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task AnExistingOutput_WithOverwrite_IsAccepted()
    {
        _h.File("clips/a_clip.laz", type: EntryType.PointCloud);

        await Validate(Request(overwrite: true));
    }

    [Test]
    public async Task ANewFile_IsRecordedBeforeLibddbWritesIt_ThenIndexedAndBuiltAsAChildOfTheTask()
    {
        _h.TrackWrites();
        var progress = new List<string>();

        await _tool.ExecuteAsync(Request("clips/new/a_clip.laz"), _h.Ctx.Object,
            new Progress<HeavyToolProgress>(p => { if (p.LogChunk != null) progress.Add(p.LogChunk); }), CancellationToken.None);

        _h.Calls.ShouldBe([
            "record clips/new/a_clip.laz", "clip clips/new/a_clip.laz", "published clips/new/a_clip.laz",
            "index clips/new/a_clip.laz", "build clips/new/a_clip.laz"]);
        _h.Recorder.SavedPaths.ShouldBe(["clips/new/a_clip.laz"]);
        _h.Recorder.SavedFolders.ShouldBe(["clips", "clips/new"], "the folders it creates are recorded too");
        _h.Recorder.Stamped.Keys.ShouldBe(["clips/new/a_clip.laz"]);
        _builds.Single().ParentJobId.ShouldBe("task-1", "the build is a row under the task, with its own name");
        _options.ShouldNotBeNull();
        (_options.Keep, _options.Match, _options.Boxes.Count, _options.Overwrite, _options.MaxBytes)
            .ShouldBe(("outside", "any", 1, false, (long?)null), "no quota, no limit");
        File.ReadAllText(_h.Local("clips/new/a_clip.laz")).ShouldBe("clipped");
        progress.ShouldContain("Clipping 'scans/site.laz': keep outside, match any, 1 box(es)");
        progress.ShouldContain("3 point(s) written, 9 point(s) read");
        progress.ShouldAllBe(l => !l.Contains(_h.Folder), "a message has no path of the server");
    }

    // The file it replaces is not the task's: never recorded, so that no rollback deletes it
    [Test]
    public async Task AReplace_IsNotRecorded_AndLibddbReplacesTheFile()
    {
        _h.File("clips/a_clip.laz", type: EntryType.PointCloud);
        _h.TrackWrites();

        await Validate(Request(overwrite: true));
        await Execute(Request(overwrite: true));

        _h.Calls.ShouldBe([
            ClipCall + " (replace)", "published clips/a_clip.laz", "index clips/a_clip.laz", "build clips/a_clip.laz"]);
        _h.Recorder.SavedPaths.ShouldBeEmpty();
        _options!.Overwrite.ShouldBeTrue();
        File.ReadAllText(_h.Local("clips/a_clip.laz")).ShouldBe("clipped");
    }

    // The limit is read when the task starts to write: what the owner has left, plus the indexed size of the file it replaces
    [TestCase(50L, false, 50L)]
    [TestCase(20L, true, 50L)]
    [TestCase(null, false, null)]
    [TestCase(null, true, null)]
    public async Task TheClipFile_IsLimitedToWhatTheOwnerCanStore_AndToNothingWithoutAQuota(long? ownerHas, bool replacing,
        long? expected)
    {
        if (replacing)
            _h.File("clips/a_clip.laz", indexedSize: 30, type: EntryType.PointCloud);
        if (ownerHas is { } left)
            _h.OwnerHas(left);

        await Execute(Request(overwrite: replacing ? true : null));

        _options!.MaxBytes.ShouldBe(expected);
    }

    [Test]
    public async Task AnOwnerWithNothingLeft_Is507_BeforeAnythingIsWritten()
    {
        _h.OwnerHas(0);
        _h.TrackWrites();

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => Execute(Request()));

        ex.StatusCode.ShouldBe(507);
        ex.Message.ShouldBe("Storage quota exceeded: the owner of this organization has 0 B left.");
        _h.Calls.ShouldBeEmpty();
        _h.Recorder.SavedPaths.ShouldBeEmpty();
    }

    // The clip file that does not fit is the 507 of the quota, with what the owner had left (not the limit libddb was given,
    // which counts the replaced file too). A new file stays recorded for the rollback; a replaced one was never touched
    [Test]
    public async Task AClipLargerThanTheLimit_Is507_AndNothingIsIndexed([Values] bool replacing)
    {
        if (replacing)
            _h.File("clips/a_clip.laz", indexedSize: 30, type: EntryType.PointCloud);
        _h.OwnerHas(20);
        _h.TrackWrites();
        LibddbFailsWith(new DdbInvalidArgumentsException("too large", DdbInvalidArgumentsException.Reasons.OutputTooLarge));

        var ex = await Should.ThrowAsync<QuotaExceededException>(() => Execute(Request(overwrite: replacing ? true : null)));

        ex.StatusCode.ShouldBe(507);
        ex.Message.ShouldBe("Storage quota exceeded: the owner of this organization has 20 B left.");
        _h.Calls.ShouldNotContain(c => c.StartsWith("index ") || c.StartsWith("build "));
        _builds.ShouldBeEmpty();
        _h.Recorder.SavedPaths.ShouldBe(replacing ? [] : ["clips/a_clip.laz"]);
        if (replacing)
            File.ReadAllText(_h.Local("clips/a_clip.laz")).ShouldBe("original");
    }

    // A refusal of libddb ("No point of the cloud matches the clip volumes.") or a cancel: the task fails as libddb says, with
    // nothing indexed. A new file stays recorded, the rollback deletes it and the folders it created; a replaced file is as it was
    [Test]
    public async Task AFailedOrCancelledClip_IsRethrown_WithNothingIndexed_AndAReplacedFileAsItWas(
        [Values] bool replacing, [Values] bool cancelled)
    {
        if (replacing)
            _h.File("clips/a_clip.laz", type: EntryType.PointCloud);
        _h.TrackWrites();
        LibddbFailsWith(cancelled
            ? new DdbCanceledException("canceled")
            : new DdbInvalidArgumentsException("No point of the cloud matches the clip volumes."));

        var ex = await Should.ThrowAsync<Exception>(() => Execute(Request(overwrite: replacing ? true : null)));

        if (cancelled)
            ex.ShouldBeAssignableTo<OperationCanceledException>();
        else
            ex.ShouldBeOfType<DdbInvalidArgumentsException>();
        _h.Calls.ShouldBe(replacing ? [ClipCall + " (replace)"] : ["record clips/a_clip.laz", ClipCall]);
        _h.Recorder.SavedPaths.ShouldBe(replacing ? [] : ["clips/a_clip.laz"]);
        File.Exists(_h.Local("clips/a_clip.laz")).ShouldBe(replacing);
        if (replacing)
            File.ReadAllText(_h.Local("clips/a_clip.laz")).ShouldBe("original");
    }
}
