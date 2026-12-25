using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Services.HeavyTasks.Photogrammetry;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The source of a photogrammetry run over a listing of a dataset: what a selection sends, what is refused as one, what is
/// left out by default and what the NodeODX rules say of the files. No libddb.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PhotogrammetrySourceTests"
/// </summary>
[TestFixture]
public sealed class PhotogrammetrySourceTests
{
    private static readonly NodeOdxPhotogrammetryEngine Engine = new();

    // "path" is a photo when it ends in .jpg, a folder when it ends in '/', a georeferenced raster in .tif, a nested
    // dataset in .ddbx; anything else is a plain file
    private static List<EntrySummary> Entries(params string[] paths) =>
    [
        .. paths.Select(p => new EntrySummary
        {
            Path = p.TrimEnd('/'),
            Type = p.EndsWith('/') ? EntryType.Directory
                : p.EndsWith(".jpg", StringComparison.Ordinal) ? EntryType.Image
                : p.EndsWith(".tif", StringComparison.Ordinal) ? EntryType.GeoRaster
                : p.EndsWith(".ddbx", StringComparison.Ordinal) ? EntryType.DroneDB
                : EntryType.Generic,
            Size = 10
        })
    ];

    private static PhotogrammetrySelection Selection(string?[] paths, params string?[] exclude) =>
        PhotogrammetrySelection.Of(TestPaths.Policy, paths, exclude);

    private static IDDB Ddb(List<EntrySummary> entries)
    {
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.FindSummaries(EntryQuery.All)).Returns(entries);
        return ddb.Object;
    }

    private static readonly string[] Survey =
    [
        "images/", "images/a.jpg", "images/b.jpg", "images2/", "images2/c.jpg", "out/", "out/a.jpg", "out/notes.txt",
        "gcp_list.txt", "cameras.json", "nested.ddbx", "nested.ddbx/inside.jpg"
    ];

    private static IEnumerable<TestCaseData> Selections()
    {
        static TestCaseData Case(string name, string?[] paths, string?[] exclude, params string[] sent) =>
            new TestCaseData(paths, exclude, sent).SetName("Sends_" + name);

        yield return Case("TheRoot_EveryFileButTheNestedDataset", [""], [],
            "cameras.json", "gcp_list.txt", "images/a.jpg", "images/b.jpg", "images2/c.jpg", "out/a.jpg", "out/notes.txt");
        yield return Case("AReIncludedChildOfAnExcludedFolder", ["", "out/a.jpg"], ["out", "images", "images2"],
            "cameras.json", "gcp_list.txt", "out/a.jpg");
        yield return Case("AFolderByWholeSegments", ["images/"], [], "images/a.jpg", "images/b.jpg");
        yield return Case("TheLetterCaseOfAnExclusion", ["images2", "gcp_list.txt"], ["Images2"], "gcp_list.txt",
            "images2/c.jpg");
        yield return Case("AFileSelectedTwice_Once", ["images", "images/a.jpg", "/images"], [], "images/a.jpg",
            "images/b.jpg");
        yield return Case("ANestedDataset_Nothing", ["nested.ddbx"], []);
    }

    [TestCaseSource(nameof(Selections))]
    public void Sends(string?[] paths, string?[] exclude, string[] sent)
    {
        var resolver = TestPhotogrammetry.Sources;

        var source = resolver.Resolve(Ddb(Entries(Survey)), Selection(paths, exclude));

        source.Files.Select(f => f.Path).ShouldBe(sent);
        source.ImageCount.ShouldBe(sent.Count(p => p.EndsWith(".jpg", StringComparison.Ordinal)));
        source.ImageBytes.ShouldBe(source.ImageCount * 10);
    }

    [TestCase("\"images\"", null, TestName = "Parse_PathsAsAText_IsRefused")]
    [TestCase("[]", null, TestName = "Parse_NoPath_IsRefused")]
    [TestCase("[1]", null, TestName = "Parse_APathThatIsNoText_IsRefused")]
    [TestCase("[null]", null, TestName = "Parse_ANullPath_IsRefused")]
    [TestCase("[\"  \"]", null, TestName = "Parse_ABlankPath_IsNotTheRoot")]
    [TestCase("[\"a/../b\"]", null, TestName = "Parse_ATraversal_IsRefused")]
    [TestCase("[\"a\"]", "\"b\"", TestName = "Parse_ExcludeAsAText_IsRefused")]
    [TestCase("[\"a\"]", "[\"a/\"]", TestName = "Parse_APathInBothLists_IsRefused")]
    [TestCase(null, "[\"a\"]", TestName = "Parse_ExcludeWithoutPaths_IsRefused")]
    public void Parse_AMalformedSelection_IsRefused(string? paths, string? exclude)
    {
        JsonElement? Value(string? json) => json == null ? null : JsonDocument.Parse(json).RootElement;

        var ex = Should.Throw<Exception>(() =>
            PhotogrammetrySelection.Parse(TestPaths.Policy, Value(paths), Value(exclude)));

        // Both answer 400
        (ex is ArgumentException or Registry.Web.Exceptions.InvalidDatasetPathException).ShouldBeTrue(ex.ToString());
    }

    [Test]
    public void APathThatIsNotInTheDataset_IsRefused_AndAnUnknownExclusionIgnored()
    {
        var resolver = TestPhotogrammetry.Sources;

        Should.Throw<ArgumentException>(() => resolver.Resolve(Ddb(Entries(Survey)), Selection(["images", "gone"])))
            .Message.ShouldContain("'gone'");
        resolver.Resolve(Ddb(Entries(Survey)), Selection(["images"], "gone")).Files.Count.ShouldBe(2);
    }

    // ---- What is left out by default ----

    private static IEnumerable<TestCaseData> Defaults()
    {
        static TestCaseData Case(string name, string[] entries, string?[] paths, params string[] excluded) =>
            new TestCaseData(entries, paths, excluded).SetName("Default_" + name);

        // The output of an earlier run is the parent of its result folders when it holds nothing else of a survey
        yield return Case("AnOutputFolder_AsAWhole",
            ["a.jpg", "out/cameras.json", "out/odm_texturing/t.png", "out/odm_dem/dsm.tif"], [""], "out");
        // At any depth, without a folder being opened
        yield return Case("DeepResults", ["p/a.jpg", "p/x/y/run/odm_report/r.pdf", "p/x/y/run/log.json"], [""],
            "p/x/y/run");
        yield return Case("ASurveyFolderKeepsItsPhotos", ["s/a.jpg", "s/odm_texturing/t.jpg", "s/opensfm/o.json"], [""],
            "s/odm_texturing", "s/opensfm");
        yield return Case("AFolderWithAGroundControlFile", ["s/gcp_list.txt:# Points", "s/odm_dem/d.laz"], [""],
            "s/odm_dem");
        yield return Case("PhotosDeeperInTheFolder", ["s/raw/a.jpg", "s/odm_dem/d.laz"], [""], "s/odm_dem");
        yield return Case("TheRootIsNeverLeftOut", ["odm_orthophoto/o.png", "log.json"], [""], "odm_orthophoto");
        yield return Case("3dTilesBesideTheResults", ["s/a.jpg", "s/odm_report/r.pdf", "s/3d_tiles/t.json"], [""],
            "s/3d_tiles", "s/odm_report");
        yield return Case("3dTilesOfSomethingElse", ["s/a.jpg", "s/3d_tiles/t.json"], [""]);
        // The textures of a mesh published from the browser are not photos, whatever the folder above is called
        yield return Case("ALocalModelBesideThePhotos",
            ["s/a.jpg", "s/websfm_model/model.obj", "s/websfm_model/texture.jpg"], [""], "s/websfm_model");
        // What the user selected is never left out, and neither is the parent of a selection
        yield return Case("ASelectedResultFolder", ["out/odm_texturing/t.png", "a.jpg"], ["a.jpg", "out/odm_texturing"]);
        yield return Case("InsideASelectedOutput", ["out/odm_dem/d.laz", "out/log.json"], ["out"], "out/odm_dem");
        yield return Case("ASelectedFileInsideTheResults", ["out/odm_dem/d.laz"], ["", "out/odm_dem/d.laz"], "out");
        // Texts and rasters the engine would misread
        yield return Case("TextFiles",
            ["points.txt:WGS84 UTM 32N", "control.TXT:+proj=utm +zone=32", "init.txt:+init=epsg:32632",
                "epsg.txt:EPSG:32632", "GCP_List.txt:# Points of the survey", "empty/gcp_list.txt", "geo.txt:x",
                "image_groups.txt:x", "README.txt:# Survey", "empty.txt"], [""], "README.txt", "empty.txt");
        yield return Case("AGeoreferencedRaster", ["a.jpg", "maps/ortho.tif"], [""], "maps/ortho.tif");
    }

    // An entry may give the first line of the file after the first ':'
    [TestCaseSource(nameof(Defaults))]
    public void Default(string[] entries, string?[] paths, string[] excluded)
    {
        var lines = entries.Select(e => e.Split(':', 2)).ToDictionary(e => e[0], e => e.ElementAtOrDefault(1));
        var listing = new PhotogrammetryListing(Entries([.. lines.Keys]));
        var review = new PhotogrammetryReview(listing, Engine, file => lines[file.Path]);

        review.DefaultExclude(Selection(paths)).Order(StringComparer.Ordinal)
            .ShouldBe(excluded.Order(StringComparer.Ordinal));
    }

    [Test]
    public void FirstLines_AreReadForABoundedNumberOfTextFiles_TheShallowestFirst()
    {
        var names = Enumerable.Range(0, PhotogrammetryReview.MaxFirstLines + 20).Select(i => $"labels/l{i:000}.txt")
            .Append("zz_gcp.txt").ToArray();
        var read = new List<string>();
        var review = new PhotogrammetryReview(new PhotogrammetryListing(Entries(names)), Engine, file =>
        {
            read.Add(file.Path);
            return "EPSG:4326";
        });

        var excluded = review.DefaultExclude(Selection([""]));

        read.Count.ShouldBe(PhotogrammetryReview.MaxFirstLines);
        read[0].ShouldBe("zz_gcp.txt");
        // A text that was not read is left out
        excluded.Count.ShouldBe(names.Length - PhotogrammetryReview.MaxFirstLines);
    }

    [TestCase(new[] { "a.jpg", "b.jpg", "geo.txt", "gcp_list.txt" }, new string[0])]
    [TestCase(new[] { "notes.json" }, new[] { "no-images" })]
    [TestCase(new[] { "a.jpg", "gcp_list.txt", "z/control.txt" }, new[] { "one-image", "several-gcp-files" })]
    public void Warnings(string[] sent, string[] codes) =>
        Engine.Warnings(Entries(sent)).Select(w => w.Code).ShouldBe(codes);
}
