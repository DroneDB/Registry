using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Builds;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Test.Common;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: the Set Coordinate System task (SetRasterCrsTool) writes the CRS into a GeoTIFF that has a local
/// one or none, the file is indexed as a GeoRaster with its footprint, the build of its entry the task queues runs
/// and succeeds, the pixels and the geotransform stay and the task log tells the old and the new CRS. The preview and
/// the suggestions answer for the same files.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~SetRasterCrsNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class SetRasterCrsNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    // 16 x 16 pixels, 3 bands of bytes, uncompressed, with a geotransform (origin 1570000 5180000, 10 m pixels) and
    // a local CRS (made with GDAL: LOCAL_CS["unnamed",UNIT["metre",1]]), and the same without any CRS
    private const string LocalCrsTiff = "SUkqAAgAAAAPAAABAwABAAAAEAAAAAEBAwABAAAAEAAAAAIBAwADAAAAwgAAAAMBAwABAAAAAQAAAAYBAwABAAAAAgAAABEBBAABAAAAPwEAABUBAwABAAAAAwAAABYBAwABAAAAEAAAABcBBAABAAAAAAMAABwBAwABAAAAAQAAAFMBAwADAAAAyAAAAA6DDAADAAAAzgAAAIKEDAAGAAAA5gAAAK+HAwAQAAAAFgEAALGHAgAJAAAANgEAAAAAAAAIAAgACAABAAEAAQAAAAAAAAAkQAAAAAAAACRAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0PQ3QQAAAACYwlNBAAAAAAAAAAABAAEAAAADAAEEAAABAAEAAgSxhwgAAAAEDAAAAQApI3VubmFtZWR8AAAAAAMEBQYICgkMDwwQFA8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SwMEBQYICgkMDwwQFA8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUAYICgkMDwwQFA8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVQkMDwwQFA8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWgwQFA8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXw8UGRIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZBIYHhUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaRUcIxggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbhggKBskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVccxskLR4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeB4oMiEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfSEsNyQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfU5ogiQwPCc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfU5oglFshyc0QSo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfU5oglFsh1RwjCo4Ri08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfU5oglFsh1RwjFd0kS08SzBAUDNEVTZIWjlMXzxQZD9UaUJYbkVcc0hgeEtkfU5oglFsh1RwjFd0kVp4lg==";
    private const string NoCrsTiff = "SUkqAAgAAAANAAABAwABAAAAEAAAAAEBAwABAAAAEAAAAAIBAwADAAAAqgAAAAMBAwABAAAAAQAAAAYBAwABAAAAAgAAABEBBAABAAAA/gAAABUBAwABAAAAAwAAABYBAwABAAAAEAAAABcBBAABAAAAAAMAABwBAwABAAAAAQAAAFMBAwADAAAAsAAAAA6DDAADAAAAtgAAAIKEDAAGAAAAzgAAAAAAAAAIAAgACAABAAEAAQAAAAAAAAAkQAAAAAAAACRAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0PQ3QQAAAACYwlNBAAAAAAAAAAAAAAADBAUGCAoJDA8MEBQPFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEsDBAUGCAoJDA8MEBQPFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAGCAoJDA8MEBQPFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFUJDA8MEBQPFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFoMEBQPFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF8PFBkSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQSGB4VHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGkVHCMYICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG4YICgbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHMbJC0eKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHgeKDIhLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH0hLDckMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH1OaIIkMDwnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH1OaIJRbIcnNEEqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH1OaIJRbIdUcIwqOEYtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH1OaIJRbIdUcIxXdJEtPEswQFAzRFU2SFo5TF88UGQ/VGlCWG5FXHNIYHhLZH1OaIJRbIdUcIxXdJFaeJY=";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private DDB _ddb = null!;
    private BuildArtifactResolver _artifacts = null!;
    private BuildRecorder _builds = null!;
    private SetRasterCrsTool _tool = null!;
    private List<string> _log = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "setrastercrs-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(_root, Org, Guid.NewGuid().ToString());
        Directory.CreateDirectory(folder);
        _ddb = new DDB(folder, _wrapper);
        _ddb.Init();
        _artifacts = TestPorts.Artifacts(_wrapper);
        _builds = new BuildRecorder();
        _log = [];
        _tool = new SetRasterCrsTool(new DatasetPathPolicy(_wrapper), TestJobs.FileIndexer());
    }

    [TearDown]
    public void TearDown()
    {
        _artifacts.Dispose();
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        Directory.Delete(_root, true);
    }

    private Entry Add(string path, string base64)
    {
        var local = Path.Combine(_ddb.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllBytes(local, Convert.FromBase64String(base64));
        _ddb.AddRaw(path);
        return _ddb.GetEntry(path)!;
    }

    private static HeavyToolRequest Request(string crs, params string[] paths) =>
        new("set-raster-crs", "1", Org, Ds, null, JsonSerializer.SerializeToElement(
            new Dictionary<string, object> { ["paths"] = paths, ["crs"] = crs }));

    private Task<HeavyToolArtifact?> Run(HeavyToolRequest request)
    {
        var ctx = new HeavyToolExecutionContext(_ddb, new DatasetKey(Org, Guid.NewGuid()), NullLogger.Instance,
            new TaskRun("task-1", null, null!), TestJobs.Scheduler(_builds, artifacts: _artifacts),
            TestJobs.DdbJobs(jobs: _builds));
        return _tool.ExecuteAsync(request, ctx, new SyncProgress<HeavyToolProgress>(p =>
        {
            if (p.LogChunk != null)
                _log.Add(p.LogChunk);
        }), CancellationToken.None);
    }

    private string LogText => string.Join('\n', _log);

    [Test]
    public async Task ALocalCrsFile_GetsEpsg2193_IsAGeoRaster_BuildsAndKeepsItsPixelsAndPosition()
    {
        const string path = "ortho/local.tif";
        var before = Add(path, LocalCrsTiff);
        before.Type.ShouldBe(EntryType.GeoRaster, "libddb indexes a file with a local CRS as a raster, with no footprint");
        before.PolygonGeometry.ShouldBeNull();
        Should.Throw<Exception>(() => _ddb.Build(path), "a raster that is nowhere on the earth cannot be built");
        _artifacts.GetBuild(_ddb, path).Build!.State.ShouldBe(BuildState.None);
        var tiffBefore = TinyTiff.Read(Path.Combine(_ddb.DatasetFolderPath, path));
        tiffBefore.Pixels.Length.ShouldBe(16 * 16 * 3);

        await Run(Request("EPSG:2193", path));

        var entry = _ddb.GetEntry(path)!;
        entry.Type.ShouldBe(EntryType.GeoRaster);
        entry.Hash.ShouldNotBe(before.Hash, "the file changed and was indexed again");
        entry.PolygonGeometry.ShouldNotBeNull("the entry has the footprint of the raster");
        entry.PolygonGeometry!.Value.GetProperty("geometry").GetProperty("type").GetString().ShouldBe("Polygon");

        var tiffAfter = TinyTiff.Read(Path.Combine(_ddb.DatasetFolderPath, path));
        tiffAfter.Pixels.ShouldBe(tiffBefore.Pixels, "only the label of the coordinates changes");
        tiffAfter.PixelScale.ShouldBe(tiffBefore.PixelScale);
        tiffAfter.TiePoint.ShouldBe(tiffBefore.TiePoint);

        _builds.Paths.ShouldBe([path], "the build of the changed file is queued, as a child of the task");
        BuildsAll();
        _artifacts.GetBuild(_ddb, path).Build!.State.ShouldBe(BuildState.Complete);

        LogText.ShouldContain("ortho/local.tif: ");
        LogText.ShouldContain("EPSG:2193");
        LogText.ShouldContain("->");
        LogText.ShouldContain("Set the coordinate system of 1 file(s)");
    }

    [Test]
    public async Task AnImageWithAGeotransformAndNoCrs_IsAGeoRasterAfterTheTask_AndTheLogSaysNone()
    {
        const string path = "ortho/nocrs.tif";
        var before = Add(path, NoCrsTiff);
        before.Type.ShouldNotBe(EntryType.GeoRaster, "a GeoTIFF without a CRS is indexed as an image");

        await Run(Request("EPSG:2193", path));

        _ddb.GetEntry(path)!.Type.ShouldBe(EntryType.GeoRaster);
        LogText.ShouldContain("none -> EPSG:2193");
        BuildsAll();
        _artifacts.GetBuild(_ddb, path).Build!.State.ShouldBe(BuildState.Complete);
    }

    [Test]
    public async Task TheSameTaskAgain_WritesNothing_AndQueuesNoBuildOfABuiltFile()
    {
        const string path = "ortho/nocrs.tif";
        Add(path, NoCrsTiff);
        await Run(Request("EPSG:2193", path));
        BuildsAll();
        var hash = _ddb.GetEntry(path)!.Hash;
        var bytes = File.ReadAllBytes(Path.Combine(_ddb.DatasetFolderPath, path));
        _builds.Paths.Clear();
        _log.Clear();

        await Run(Request("EPSG:2193", path));

        File.ReadAllBytes(Path.Combine(_ddb.DatasetFolderPath, path)).ShouldBe(bytes);
        _ddb.GetEntry(path)!.Hash.ShouldBe(hash);
        _builds.Paths.ShouldBeEmpty("an unchanged file that is built is not built again");
        LogText.ShouldContain("already EPSG:2193");
    }

    [Test]
    public async Task ATextTheFileCannotHold_FailsTheTaskNamingTheFile_AndLeavesItAsItWas()
    {
        const string path = "ortho/nocrs.tif";
        Add(path, NoCrsTiff);
        var bytes = File.ReadAllBytes(Path.Combine(_ddb.DatasetFolderPath, path));

        var ex = await Should.ThrowAsync<RasterCrsFailedException>(() => Run(Request("+proj=eqearth", path)));

        ex.Message.ShouldContain(path);
        File.ReadAllBytes(Path.Combine(_ddb.DatasetFolderPath, path)).ShouldBe(bytes);
        _builds.Paths.ShouldBeEmpty();
    }

    [Test]
    public void ThePreview_AnswersForTheFiles_WithTheFootprintUnderTheCrsAsked_AndTheSuggestionsAreAnAnswer()
    {
        Add("ortho/local.tif", LocalCrsTiff);
        Add("ortho/nocrs.tif", NoCrsTiff);

        using var preview = JsonDocument.Parse(_ddb.PreviewRasterCrs(["ortho/local.tif", "ortho/nocrs.tif"], "EPSG:2193"));
        var files = preview.RootElement.GetProperty("files");
        files.GetArrayLength().ShouldBe(2);
        foreach (var file in files.EnumerateArray())
        {
            file.GetProperty("placeable").GetBoolean().ShouldBeTrue(file.ToString());
            file.GetProperty("footprint").GetArrayLength().ShouldBe(5);
        }

        using var current = JsonDocument.Parse(_ddb.PreviewRasterCrs(["ortho/local.tif"], null));
        var now = current.RootElement.GetProperty("files")[0];
        now.GetProperty("current").GetProperty("kind").GetString().ShouldBe("local");
        now.GetProperty("placeable").GetBoolean().ShouldBeTrue("with no CRS asked it tells that the file has a georeference");
        now.GetProperty("footprint").ValueKind.ShouldBe(JsonValueKind.Null, "no CRS puts it on the earth yet");

        using var suggestions = JsonDocument.Parse(_ddb.SuggestRasterCrs(["ortho/nocrs.tif", "ortho/local.tif"]));
        var suggested = suggestions.RootElement.GetProperty("files");
        suggested.EnumerateArray().Select(f => f.GetProperty("path").GetString()).ShouldBe(["ortho/nocrs.tif", "ortho/local.tif"]);
        suggested.EnumerateArray().ShouldAllBe(f => f.GetProperty("suggestions").ValueKind == JsonValueKind.Array);

        Should.Throw<Exception>(() => _ddb.PreviewRasterCrs([], "+proj=eqearth"),
            "libddb refuses a CRS a GeoTIFF cannot hold, with no file read");
    }

    // What the queue of the task holds is built on libddb now, as a worker does
    private void BuildsAll()
    {
        foreach (var path in _builds.Paths.Distinct())
            _ddb.Build(path);
    }

    // The builds the scheduler queues, none of which runs
    private sealed class BuildRecorder : IBackgroundJobsProcessor
    {
        public List<string> Paths { get; } = [];

        public string EnqueueIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta) => Record(meta);

        public string EnqueueIndexed<T>(Expression<Func<T, Task>> methodCall, IndexPayload meta) => Record(meta);

        public string ScheduleIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta, TimeSpan delay) =>
            Record(meta);

        public string Enqueue<T>(Expression<Func<T, Task>> methodCall) => throw new NotSupportedException();

        public string Schedule<T>(Expression<Action<T>> methodCall, TimeSpan delay) => throw new NotSupportedException();

        public string Schedule<T>(Expression<Func<T, Task>> methodCall, TimeSpan delay) =>
            throw new NotSupportedException();

        public bool Delete(string jobId) => false;

        public bool Delete(string jobId, string fromState) => false;

        public bool Requeue(string jobId) => false;

        public JobStatus GetJobStatus(string jobId) => JobStatus.Enqueued;

        public StoredJob? GetStoredJob(string jobId) => null;

        public string? GetJobParameter(string jobId, string name) => null;

        private string Record(IndexPayload meta)
        {
            Paths.Add(meta.Path!);
            return Paths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    // The pixel bytes and the georeference tags of a classic little-endian TIFF, enough to tell that a file kept both
    private sealed record TinyTiff(byte[] Pixels, double[] PixelScale, double[] TiePoint)
    {
        public static TinyTiff Read(string file)
        {
            var b = File.ReadAllBytes(file);
            var ifd = (int)BitConverter.ToUInt32(b, 4);
            var count = BitConverter.ToUInt16(b, ifd);
            var tags = new Dictionary<int, (int Type, int Count, int At)>();
            for (var i = 0; i < count; i++)
            {
                var e = ifd + 2 + i * 12;
                tags[BitConverter.ToUInt16(b, e)] = (BitConverter.ToUInt16(b, e + 2), (int)BitConverter.ToUInt32(b, e + 4), e + 8);
            }

            int At((int Type, int Count, int At) t) =>
                t.Count * (t.Type == 3 ? 2 : t.Type == 12 ? 8 : 4) <= 4 ? t.At : (int)BitConverter.ToUInt32(b, t.At);

            int[] Ints(int tag)
            {
                var t = tags[tag];
                var at = At(t);
                return [.. Enumerable.Range(0, t.Count).Select(i => t.Type == 3
                    ? BitConverter.ToUInt16(b, at + i * 2)
                    : (int)BitConverter.ToUInt32(b, at + i * 4))];
            }

            double[] Doubles(int tag)
            {
                var t = tags[tag];
                var at = At(t);
                return [.. Enumerable.Range(0, t.Count).Select(i => BitConverter.ToDouble(b, at + i * 8))];
            }

            var offsets = Ints(273);
            var sizes = Ints(279);
            var pixels = offsets.Zip(sizes, (o, s) => b[o..(o + s)]).SelectMany(x => x).ToArray();
            return new TinyTiff(pixels, Doubles(33550), Doubles(33922));
        }
    }
}
