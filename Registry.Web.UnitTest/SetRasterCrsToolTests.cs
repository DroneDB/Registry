using System;
using System.Collections.Generic;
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
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The Set Coordinate System heavy tool: it declares its files as outputs only and has no write record (each file is its
/// own commit), refuses what is no GeoTIFF raster or a text libddb refuses before anything is written (400) and a file
/// that is not indexed (404), writes the files one after the other, indexes each and queues its build when it changed or
/// has none, goes on after a file that fails and ends failed naming it, stops between two files on a cancel without
/// leaving a replaced file unindexed, and does the same on a second run.
/// </summary>
[TestFixture]
public class SetRasterCrsToolTests
{
    private const string Ortho = "ortho/";

    private OutputToolHarness _h = null!;
    private List<IndexPayload> _builds = null!;
    private SetRasterCrsTool _tool = null!;
    private List<string> _log = null!;

    // What libddb reads in each file now, the build state each entry has, the files whose write fails and the ones whose
    // index fails
    private Dictionary<string, RasterCrsInfo> _crs = null!;
    private HashSet<string> _built = null!;
    private Dictionary<string, Exception> _failing = null!;
    private Dictionary<string, Exception> _indexFailing = null!;

    [SetUp]
    public void SetUp()
    {
        _h = new OutputToolHarness();
        _builds = [];
        _log = [];
        _crs = [];
        _built = [];
        _failing = [];
        _indexFailing = [];

        _h.Ddb.Setup(d => d.SetRasterCrs(It.IsAny<string>(), It.IsAny<string>())).Returns((string path, string crs) =>
        {
            _h.Calls.Add($"set {path}");
            if (_failing.TryGetValue(path, out var failure))
                throw failure;

            var previous = _crs.GetValueOrDefault(path) ?? NoCrs;
            var requested = Epsg(crs);
            var changed = previous.Epsg != requested.Epsg;
            if (changed)
                _crs[path] = requested;
            return new RasterCrsChange { Changed = changed, Previous = previous, Current = requested };
        });
        _h.Ddb.Setup(d => d.AddRawBatch(It.IsAny<IReadOnlyList<string>>())).Returns((IReadOnlyList<string> paths) =>
        {
            foreach (var p in paths)
            {
                if (_indexFailing.TryGetValue(p, out var failure))
                    throw failure;
                _h.Calls.Add("index " + p);
            }

            return [.. paths.Select(p => new Entry { Path = p, Hash = "h-" + p, Type = EntryType.GeoRaster })];
        });
        _h.Ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>())).Returns(
            (IReadOnlyList<string> paths) => paths.Select(p => TestBuilds.Build(_h.Folder, p, EntryType.GeoRaster,
                "h-" + p, _built.Contains(p) ? BuildState.Complete : BuildState.None)).ToArray());
        var jobs = new Mock<IBackgroundJobsProcessor>();
        jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Action<DdbJobs>>, IndexPayload>((_, meta) =>
            {
                _h.Calls.Add("build " + meta.Path);
                _builds.Add(meta);
            })
            .Returns("build-job");
        _h.Ctx.SetupGet(c => c.BuildQueue).Returns(TestJobs.Scheduler(jobs.Object));
        _tool = new SetRasterCrsTool(TestPaths.Policy, TestJobs.FileIndexer());
    }

    [TearDown]
    public void TearDown() => _h.Dispose();

    private static readonly RasterCrsInfo NoCrs = new() { Kind = "none" };

    private static RasterCrsInfo Epsg(string text) => new()
    {
        Kind = "projected", Epsg = int.Parse(text["EPSG:".Length..], System.Globalization.CultureInfo.InvariantCulture), Name = "Name of " + text,
        Wkt = "PROJCRS[\"Name of " + text + "\"]"
    };

    // An indexed image (a GeoTIFF without a coordinate system is indexed as one)
    private void Image(string path) => _h.File(path, type: EntryType.Image);

    private string[] Files(int count)
    {
        var files = Enumerable.Range(1, count).Select(i => $"{Ortho}f{i:00}.tif").ToArray();
        foreach (var file in files)
            Image(file);
        return files;
    }

    private static HeavyToolRequest Request(string? crs, params string[] paths) =>
        new("set-raster-crs", "1", "org", "ds", null, JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["paths"] = paths, ["crs"] = crs }.Where(kv => kv.Value != null)
                .ToDictionary()));

    // The context of a submit: the one of a run is an execution context
    private Mock<IHeavyToolValidationContext> SubmitContext()
    {
        var ctx = new Mock<IHeavyToolValidationContext>();
        ctx.SetupGet(c => c.Ddb).Returns(_h.Ddb.Object);
        return ctx;
    }

    private Task Submit(HeavyToolRequest request) =>
        _tool.ValidateAsync(request, SubmitContext().Object, CancellationToken.None);

    private Task<HeavyToolArtifact?> Execute(HeavyToolRequest request, CancellationToken ct = default) =>
        _tool.ExecuteAsync(request, _h.Ctx.Object,
            new SyncProgress<HeavyToolProgress>(p => { if (p.LogChunk != null) _log.Add(p.LogChunk); }), ct);

    #region What it declares

    [Test]
    public void ItDeclaresItsFilesAsOutputsOnly_HasNoWriteRecord_AndNeedsTheRightToEdit()
    {
        var request = Request("EPSG:2193", "./ortho/a.tif", "ortho/a.tif", "ortho/A.tif", "ortho/b.tif");

        _tool.Id.ShouldBe("set-raster-crs");
        _tool.OutputPaths(request).ShouldBe(["ortho/a.tif", "ortho/A.tif", "ortho/b.tif"],
            "a file named twice is one file; a path in another letter case is another file of the dataset");
        _tool.InputPaths(request).ShouldBeEmpty("a task that reads what it writes would be refused");
        _tool.AddsDatasetFiles.ShouldBeFalse("the storage quota does not apply: the file grows by its metadata");
        _tool.CommitsItsResult.ShouldBeFalse();
        ((IHeavyTool)_tool).HasWriteRecord.ShouldBeFalse("each file is its own commit, and a lost task runs again from the first");
        _tool.SubmitAction.ShouldBe(PermissionMatrix.EntryEdit);
        _tool.RequiredAccess.ShouldBe(HeavyToolPermission.Write);
        _tool.ProducesArtifact.ShouldBeFalse();
    }

    [Test]
    public void TheLabel_IsThePathOfOneFile_AndTheNumberOfFiles()
    {
        _tool.Label(Request("EPSG:2193", "./ortho/a.tif")).ShouldBe("ortho/a.tif");
        _tool.Label(Request("EPSG:2193", Files(12))).ShouldBe("12 files");
    }

    [Test]
    public void TheSchema_NamesBothParameters_AndTheLimits()
    {
        var schema = _tool.InputSchema.RootElement;

        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["paths", "crs"]);
        schema.GetProperty("properties").GetProperty("paths").GetProperty("maxItems").GetInt32().ShouldBe(100);
        schema.GetProperty("properties").GetProperty("crs").GetProperty("maxLength").GetInt32().ShouldBe(16384);
        schema.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
    }

    [TestCase(2193, "NZGD2000", null, "EPSG:2193 (NZGD2000)")]
    [TestCase(2193, null, "PROJCRS[\"x\"]", "EPSG:2193")]
    [TestCase(null, "Drawing", "LOCAL_CS[\"Drawing\",\n   UNIT[\"metre\",1]]", "LOCAL_CS[\"Drawing\", UNIT[\"metre\",1]]")]
    [TestCase(null, null, null, "none")]
    public void ACoordinateSystem_IsTold_AsItsCodeAndName_OrItsWkt_OrNone(int? epsg, string? name, string? wkt,
        string expected) =>
        SetRasterCrsTool.Describe(new RasterCrsInfo { Epsg = epsg, Name = name, Wkt = wkt }).ShouldBe(expected);

    #endregion

    #region What is refused at the submit

    [Test]
    public async Task AGeoTiffRaster_IsAccepted_AndTheTextIsChecked_ByLibddb_WithNoFileRead()
    {
        Image("ortho/a.tif");

        await Submit(Request("EPSG:2193", "ortho/a.tif"));

        _h.Ddb.Verify(d => d.PreviewRasterCrs(It.Is<IReadOnlyList<string>>(p => p.Count == 0), "EPSG:2193"), Times.Once);
        _h.Ddb.Verify(d => d.PreviewRasterCrs(It.Is<IReadOnlyList<string>>(p => p.Count > 0), It.IsAny<string?>()),
            Times.Never);
        _h.Calls.ShouldBeEmpty();
    }

    [TestCase(EntryType.GeoRaster)]
    [TestCase(EntryType.Image)]
    [TestCase(EntryType.Panorama)]
    public async Task ARasterAnImageAndAPanorama_AreEligible_InAnyLetterCaseOfTheExtension(EntryType type)
    {
        _h.File("ortho/a.TIFF", type: type);
        _h.File("ortho/b.Cog", type: type);

        await Submit(Request("EPSG:2193", "ortho/a.TIFF", "ortho/b.Cog"));
    }

    [TestCase(EntryType.GeoImage)]
    [TestCase(EntryType.Generic)]
    [TestCase(EntryType.PointCloud)]
    [TestCase(EntryType.Directory)]
    public async Task AnEntryOfAnotherType_Is400(EntryType type)
    {
        _h.File("ortho/photo.tif", type: type);

        var ex = await Should.ThrowAsync<BadRequestException>(() => Submit(Request("EPSG:2193", "ortho/photo.tif")));

        ex.Message.ShouldContain("ortho/photo.tif");
    }

    [TestCase("ortho/a.jp2")]
    [TestCase("ortho/a.j2k")]
    [TestCase("ortho/a.dxf")]
    [TestCase("ortho/a")]
    public async Task AFileThatIsNoGeoTiffByItsName_Is400_WithoutAskingTheIndex(string path)
    {
        var ex = await Should.ThrowAsync<BadRequestException>(() => Submit(Request("EPSG:2193", path)));

        ex.Message.ShouldContain(path);
        _h.Ddb.Verify(d => d.GetEntry(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task AFileThatIsNotInTheIndex_Is404()
    {
        Image("ortho/a.tif");

        await Should.ThrowAsync<NotFoundException>(() =>
            Submit(Request("EPSG:2193", "ortho/a.tif", "ortho/missing.tif")));
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(100, true)]
    [TestCase(101, false)]
    public async Task OneToAHundredFiles_AreAccepted(int count, bool accepted)
    {
        var files = Files(count);

        if (accepted)
            await Submit(Request("EPSG:2193", files));
        else
            await Should.ThrowAsync<BadRequestException>(() => Submit(Request("EPSG:2193", files)));
    }

    [TestCase(16384, true)]
    [TestCase(16385, false)]
    public async Task TheCoordinateSystemText_HasAtMost16384Characters(int length, bool accepted)
    {
        Image("ortho/a.tif");
        var crs = new string('x', length);

        if (accepted)
            await Submit(Request(crs, "ortho/a.tif"));
        else
        {
            await Should.ThrowAsync<BadRequestException>(() => Submit(Request(crs, "ortho/a.tif")));
            _h.Ddb.Verify(d => d.PreviewRasterCrs(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>()), Times.Never);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task ARequestWithoutACoordinateSystem_Is400(string? crs)
    {
        Image("ortho/a.tif");

        await Should.ThrowAsync<BadRequestException>(() => Submit(Request(crs, "ortho/a.tif")));
    }

    [Test]
    public async Task ATextLibddbRefuses_Is400_WithItsMessage_AndNoFileIsTouched()
    {
        Image("ortho/a.tif");
        _h.Ddb.Setup(d => d.PreviewRasterCrs(It.IsAny<IReadOnlyList<string>>(), "abc"))
            .Throws(new DdbInvalidArgumentsException("'abc' is not a coordinate system"));

        var ex = await Should.ThrowAsync<InvalidFieldException>(() => Submit(Request("abc", "ortho/a.tif")));

        ex.Message.ShouldBe("'abc' is not a coordinate system");
        ex.Field.ShouldBe("crs");
        _h.Calls.ShouldBeEmpty();
        _h.Ddb.Verify(d => d.SetRasterCrs(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task APathLibddbDoesNotFind_Is404()
    {
        Image("ortho/a.tif");
        _h.Ddb.Setup(d => d.PreviewRasterCrs(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>()))
            .Throws(new DdbNotFoundException("not in the index"));

        await Should.ThrowAsync<NotFoundException>(() => Submit(Request("EPSG:2193", "ortho/a.tif")));
    }

    [Test]
    public async Task AnotherFailureOfLibddb_IsNoRefusalOfTheRequest()
    {
        Image("ortho/a.tif");
        _h.Ddb.Setup(d => d.PreviewRasterCrs(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>()))
            .Throws(new InvalidOperationException("the database is corrupt"));

        await Should.ThrowAsync<InvalidOperationException>(() => Submit(Request("EPSG:2193", "ortho/a.tif")));
    }

    #endregion

    #region The run

    [Test]
    public async Task EachFile_IsWritten_Indexed_AndBuiltAsAChildOfTheTask_BeforeTheNext()
    {
        var files = Files(3);
        // The paths of a dataset tell letter case apart: the same name in capitals is a file of its own
        Image("ortho/F01.tif");

        await Execute(Request("EPSG:2193", [.. files, "./ortho/f01.tif", "ortho/F01.tif"]));

        _h.Calls.ShouldBe([
            "set ortho/f01.tif", "index ortho/f01.tif", "build ortho/f01.tif",
            "set ortho/f02.tif", "index ortho/f02.tif", "build ortho/f02.tif",
            "set ortho/f03.tif", "index ortho/f03.tif", "build ortho/f03.tif",
            "set ortho/F01.tif", "index ortho/F01.tif", "build ortho/F01.tif"]);
        _builds.ShouldAllBe(b => b.ParentJobId == "task-1", "the builds are rows under the task, with their own names");
    }

    [Test]
    public async Task TheLog_NamesEachFile_ItsPreviousCoordinateSystem_AndTheNewOne()
    {
        Files(3);
        _crs["ortho/f02.tif"] = new RasterCrsInfo { Kind = "local", Wkt = "LOCAL_CS[\"Drawing\"]" };
        _crs["ortho/f03.tif"] = Epsg("EPSG:2113");

        await Execute(Request("EPSG:2193", "ortho/f01.tif", "ortho/f02.tif", "ortho/f03.tif"));

        _log.ShouldContain("ortho/f01.tif: none -> EPSG:2193 (Name of EPSG:2193)");
        _log.ShouldContain("ortho/f02.tif: LOCAL_CS[\"Drawing\"] -> EPSG:2193 (Name of EPSG:2193)");
        _log.ShouldContain("ortho/f03.tif: EPSG:2113 (Name of EPSG:2113) -> EPSG:2193 (Name of EPSG:2193)");
    }

    [Test]
    public async Task AFileThatHasTheCoordinateSystemAndIsBuilt_IsIndexed_ButNotBuiltAgain()
    {
        Image("ortho/a.tif");
        _crs["ortho/a.tif"] = Epsg("EPSG:2193");
        _built.Add("ortho/a.tif");

        await Execute(Request("EPSG:2193", "ortho/a.tif"));

        _h.Calls.ShouldBe(["set ortho/a.tif", "index ortho/a.tif"]);
        _builds.ShouldBeEmpty();
        _log.ShouldContain("ortho/a.tif: already EPSG:2193 (Name of EPSG:2193), not written");
    }

    [Test]
    public async Task AFileThatHasTheCoordinateSystemAndNoGoodBuild_IsIndexedAndBuilt()
    {
        // The server stopped after the rename of this file and before its index: the entry has its old build state
        Image("ortho/a.tif");
        _crs["ortho/a.tif"] = Epsg("EPSG:2193");

        await Execute(Request("EPSG:2193", "ortho/a.tif"));

        _h.Calls.ShouldBe(["set ortho/a.tif", "index ortho/a.tif", "build ortho/a.tif"]);
    }

    [Test]
    public async Task AChangedFile_IsBuilt_WhateverBuildItsEntryHad()
    {
        Image("ortho/a.tif");
        _built.Add("ortho/a.tif");

        await Execute(Request("EPSG:2193", "ortho/a.tif"));

        _h.Calls.ShouldBe(["set ortho/a.tif", "index ortho/a.tif", "build ortho/a.tif"]);
    }

    [Test]
    public async Task ASecondRun_WritesNothing_AndBuildsOnlyWhatHasNoBuild()
    {
        var files = Files(3);
        var request = Request("EPSG:2193", files);
        await Execute(request);
        // The builds of the first run ended, but the third failed
        _built.UnionWith(files[..2]);
        _h.Calls.Clear();
        _builds.Clear();

        await Execute(request);

        _h.Calls.ShouldBe([
            "set ortho/f01.tif", "index ortho/f01.tif",
            "set ortho/f02.tif", "index ortho/f02.tif",
            "set ortho/f03.tif", "index ortho/f03.tif", "build ortho/f03.tif"]);
        _crs.Values.ShouldAllBe(c => c.Epsg == 2193);
    }

    [Test]
    public async Task OneFileOfTwelveThatFails_LeavesTheOthersDone_AndFailsTheTaskNamingIt()
    {
        var files = Files(12);
        _failing[files[11]] = new DdbInvalidArgumentsException(
            $"Cannot read '{_h.Local(files[11])}': the file has no georeference");

        var ex = await Should.ThrowAsync<RasterCrsFailedException>(() => Execute(Request("EPSG:2193", files)));

        ex.Message.ShouldStartWith("Failed for 1 of 12 file(s). ");
        ex.Message.ShouldContain("'ortho/f12.tif': ");
        ex.Message.ShouldContain("the file has no georeference");
        ex.Message.Contains(_h.Folder, StringComparison.Ordinal).ShouldBeFalse("the message is read by anyone who reads the task");
        _h.Calls.Count(c => c.StartsWith("index ", StringComparison.Ordinal)).ShouldBe(11);
        _h.Calls.Count(c => c.StartsWith("build ", StringComparison.Ordinal)).ShouldBe(11);
        _h.Calls.ShouldNotContain("index ortho/f12.tif");
        _log.ShouldContain(l => l.StartsWith("ortho/f12.tif: failed: ", StringComparison.Ordinal) && l.Contains("no georeference", StringComparison.Ordinal));
    }

    [Test]
    public async Task EveryFileThatFails_IsNamedWithItsOwnReason()
    {
        var files = Files(3);
        _failing[files[0]] = new DdbInvalidArgumentsException("The file has no georeference");
        _failing[files[2]] = new InvalidOperationException("No space left on the device");

        var ex = await Should.ThrowAsync<RasterCrsFailedException>(() => Execute(Request("EPSG:2193", files)));

        ex.Message.ShouldContain("'ortho/f01.tif': The file has no georeference");
        ex.Message.ShouldContain("'ortho/f03.tif': No space left on the device");
        ex.Message.ShouldNotContain("f02");
        _h.Calls.ShouldContain("build ortho/f02.tif");
    }

    // The index of a replaced file meets an error that passes: the run ends with it, for the retry policy of the task, and
    // the run after it writes nothing a second time, and indexes and builds the file
    [TestCase(typeof(DdbBusyException))]
    [TestCase(typeof(DdbBuildInProgressException))]
    [TestCase(typeof(DdbRetryableException))]
    public async Task AnIndexErrorThatPasses_EndsTheRunForItsRetry_WhichIndexesAndBuildsTheReplacedFile(Type error)
    {
        var files = Files(2);
        var request = Request("EPSG:2193", files);
        _indexFailing[files[0]] = (Exception)Activator.CreateInstance(error, "the index is busy")!;

        var ex = await Should.ThrowAsync<Exception>(() => Execute(request));

        ex.ShouldBeOfType(error);
        DdbRetriedJob.IsRetried(ex).ShouldBeTrue("the task runs again");
        _crs[files[0]].Epsg.ShouldBe(2193, "libddb replaced the file before its index failed");
        _h.Calls.ShouldBe(["set ortho/f01.tif"], "the run stops at the file: its retry starts from the first");

        _indexFailing.Clear();
        _h.Calls.Clear();

        await Execute(request);

        _h.Calls.ShouldBe([
            "set ortho/f01.tif", "index ortho/f01.tif", "build ortho/f01.tif",
            "set ortho/f02.tif", "index ortho/f02.tif", "build ortho/f02.tif"]);
    }

    [TestCase(true, "'ortho/f01.tif': the coordinate system was set, but the file could not be indexed: the index is damaged")]
    [TestCase(false, "'ortho/f01.tif': the index is damaged")]
    public async Task AnIndexErrorThatDoesNotPass_IsAFailureOfThatFile_ThatSaysWhetherItWasChanged(bool changed,
        string expected)
    {
        var files = Files(2);
        if (!changed)
            _crs[files[0]] = Epsg("EPSG:2193");
        _indexFailing[files[0]] = new InvalidOperationException("the index is damaged");

        var ex = await Should.ThrowAsync<RasterCrsFailedException>(() => Execute(Request("EPSG:2193", files)));

        ex.Message.ShouldBe($"Failed for 1 of 2 file(s). {expected}");
        _h.Calls.ShouldContain("build ortho/f02.tif");
    }

    // A task that was lost, or whose file was replaced by an upload that is not a raster, finds the entry gone: it is a
    // failure of that file at the run, the submit having been the check of the index
    [Test]
    public async Task AFileThatIsNotIndexedAtTheRun_IsAFailureOfThatFileAlone()
    {
        Image("ortho/a.tif");
        _failing["ortho/gone.tif"] = new DdbNotFoundException("The file does not exist");

        await _tool.ValidateAsync(Request("EPSG:2193", "ortho/gone.tif", "ortho/a.tif"), _h.Ctx.Object,
            CancellationToken.None);
        var ex = await Should.ThrowAsync<RasterCrsFailedException>(() =>
            Execute(Request("EPSG:2193", "ortho/gone.tif", "ortho/a.tif")));

        ex.Message.ShouldContain("'ortho/gone.tif': The file does not exist");
        _h.Calls.ShouldContain("build ortho/a.tif");
    }

    // The tool tells a submit from a run by the context it is given: the runner's own contexts, not a mock
    [Test]
    public async Task ASubmitReadsTheIndex_AndARunDoesNot_WithTheContextsTheRunnerGives()
    {
        var submit = new Registry.Web.Services.HeavyTasks.Adapters.HeavyToolValidationContext(_h.Ddb.Object, null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var run = TestJobs.ExecutionContext(_h.Ddb.Object);
        var request = Request("EPSG:2193", "ortho/gone.tif");

        await Should.ThrowAsync<NotFoundException>(() => _tool.ValidateAsync(request, submit, CancellationToken.None));
        await _tool.ValidateAsync(request, run, CancellationToken.None);
    }

    [Test]
    public async Task ACancelDuringTheSecondFile_IndexesAndBuildsThatFile_AndLeavesTheThirdAlone()
    {
        var files = Files(3);
        using var cts = new CancellationTokenSource();
        // libddb has replaced the second file when the cancel arrives: its call still answers changed
        _h.Ddb.Setup(d => d.SetRasterCrs(files[1], It.IsAny<string>())).Returns((string path, string crs) =>
        {
            _h.Calls.Add($"set {path}");
            cts.Cancel();
            _crs[path] = Epsg(crs);
            return new RasterCrsChange { Changed = true, Previous = NoCrs, Current = Epsg(crs) };
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Execute(Request("EPSG:2193", files), cts.Token));

        _h.Calls.ShouldBe([
            "set ortho/f01.tif", "index ortho/f01.tif", "build ortho/f01.tif",
            "set ortho/f02.tif", "index ortho/f02.tif", "build ortho/f02.tif"]);
        _h.Ddb.Verify(d => d.SetRasterCrs(files[2], It.IsAny<string>()), Times.Never);
        _crs.ContainsKey(files[2]).ShouldBeFalse();
    }

    [Test]
    public async Task ACancelThatStopsLibddbBeforeItReplacesTheFile_LeavesThatFileAndTheRestAlone()
    {
        var files = Files(3);
        using var cts = new CancellationTokenSource();
        _h.Ddb.Setup(d => d.SetRasterCrs(files[1], It.IsAny<string>())).Returns((string path, string _) =>
        {
            _h.Calls.Add($"set {path}");
            cts.Cancel();
            throw new DdbCanceledException();
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Execute(Request("EPSG:2193", files), cts.Token));

        _h.Calls.ShouldBe([
            "set ortho/f01.tif", "index ortho/f01.tif", "build ortho/f01.tif", "set ortho/f02.tif"]);
    }

    [Test]
    public async Task ACancelBeforeTheFirstFile_TouchesNothing()
    {
        var files = Files(2);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => Execute(Request("EPSG:2193", files), cts.Token));

        _h.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task TheDatasetFolderOfTheServer_IsNeverInTheLog()
    {
        Files(2);
        _failing["ortho/f02.tif"] = new InvalidOperationException($"Cannot write {_h.Local("ortho/f02.tif")}");

        await Should.ThrowAsync<RasterCrsFailedException>(() => Execute(Request("EPSG:2193", "ortho/f01.tif", "ortho/f02.tif")));

        _log.ShouldNotContain(l => l.Contains(_h.Folder, StringComparison.Ordinal));
    }

    #endregion
}
