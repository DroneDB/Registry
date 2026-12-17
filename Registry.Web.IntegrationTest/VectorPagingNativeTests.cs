using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: the pages of a vector query, filtered by a box or not, hold each matching feature once and
/// together numberMatched (the count of the same query), as WFS pages them (count, startIndex). The first page of a box
/// was read in the order of the spatial index of the GeoPackage and the next ones in the order of the feature ids, so
/// pages repeated some features and never returned others. A page of a box was also cut from the features whose
/// envelope meets the box, before the test of their geometry, so it came short and the last matches were never read.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~VectorPagingNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class VectorPagingNativeTests
{
    private const string Layer = "points";
    private const int Side = 60;
    private const int PageSize = 250;

    private const string NearMissLayer = "nearmisses";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private string _gpkg = null!;
    private string _nearMissGpkg = null!;
    private readonly List<long> _nearMissMatches = [];

    // A grid of Side x Side points, written row by row: the ids follow the rows, the spatial index does not
    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "vectorpaging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _wrapper.Init(_root);

        var features = new StringBuilder();
        for (var row = 0; row < Side; row++)
        for (var column = 0; column < Side; column++)
        {
            if (features.Length > 0) features.Append(',');
            features.Append(CultureInfo.InvariantCulture,
                $"{{\"type\":\"Feature\",\"properties\":{{\"n\":{row * Side + column}}},\"geometry\":{{\"type\":\"Point\"," +
                $"\"coordinates\":[{9 + column * 0.001},{45 + row * 0.001}]}}}}");
        }

        _gpkg = BuildLayer(Layer, features.ToString());

        // In the order of the ids: lines that enter the box (matches) and diagonals that pass beside its north-west
        // corner, whose envelope meets the box while their geometry does not (near misses), two near misses after
        // each match
        var nearMisses = new StringBuilder();
        for (var n = 0; n < 30; n++)
        {
            var match = n % 3 == 0;
            if (match) _nearMissMatches.Add(n);
            // A match runs east at y = 45.3 + d into the box; a near miss is the line y = x + 36.5 + d
            var d = n * 0.01;
            var line = match
                ? FormattableString.Invariant($"[[9.5,{45.3 + d}],[10.5,{45.3 + d}]]")
                : FormattableString.Invariant($"[[9.0,{45.5 + d}],[10.5,{47.0 + d}]]");
            if (nearMisses.Length > 0) nearMisses.Append(',');
            nearMisses.Append(CultureInfo.InvariantCulture,
                $"{{\"type\":\"Feature\",\"properties\":{{\"n\":{n}}},\"geometry\":{{\"type\":\"LineString\"," +
                $"\"coordinates\":{line}}}}}");
        }

        _nearMissGpkg = BuildLayer(NearMissLayer, nearMisses.ToString());
    }

    // Adds and builds a GeoJSON layer of the features and returns the GeoPackage of its build
    private string BuildLayer(string name, string features)
    {
        File.WriteAllText(Path.Combine(_root, name + ".geojson"),
            $"{{\"type\":\"FeatureCollection\",\"features\":[{features}]}}");
        _wrapper.Add(_root, Path.Combine(_root, name + ".geojson"));
        _wrapper.Build(_root, name + ".geojson");

        var build = _wrapper.GetBuildArtifacts(_root, [name + ".geojson"]).Single().Build.ShouldNotBeNull();
        var artifact = build.Artifacts.Single(a => a.Role == ArtifactRoles.VectorGpkg);
        return _wrapper.ResolveBuildFile(_root, build.BuildKey!, artifact.Path).ShouldNotBeNull().Path;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        // libddb keeps the GeoPackages it queried open; on Windows an open file cannot be deleted
        _wrapper.ReleaseConnections(_root);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    // The features of a page: their id and their "n"
    private List<(long Id, long N)> Features(string gpkg, VectorQuery query)
    {
        using var json = JsonDocument.Parse(_wrapper.QueryVector(gpkg, query));
        return json.RootElement.GetProperty("features").EnumerateArray()
            .Select(f => (f.GetProperty("id").GetInt64(), f.GetProperty("properties").GetProperty("n").GetInt64()))
            .ToList();
    }

    // Every page of the query, in pages of pageSize, as a WFS client reads them: until numberMatched
    private (long Matched, List<(long Id, long N)> Features, List<int> PageSizes) Read(string gpkg, string layer,
        double[]? bbox, int pageSize)
    {
        var query = new VectorQuery(layer, bbox, "EPSG:4326", null, pageSize, 0, "geojson");
        var matched = _wrapper.CountVector(gpkg, query);
        var features = new List<(long Id, long N)>();
        var pageSizes = new List<int>();
        for (var start = 0; start < matched; start += pageSize)
        {
            var page = Features(gpkg, query with { StartIndex = start });
            pageSizes.Add(page.Count);
            features.AddRange(page);
        }

        return (matched, features, pageSizes);
    }

    private (long Matched, List<long> Ids) Pages(double[]? bbox)
    {
        var (matched, features, _) = Read(_gpkg, Layer, bbox, PageSize);
        return (matched, features.Select(f => f.Id).ToList());
    }

    [Test]
    public void ThePagesOfABox_HoldEachMatchOnce()
    {
        // The middle of the grid: columns and rows 15 to 44, 30 x 30 points
        var (matched, ids) = Pages([9.0145, 45.0145, 9.0445, 45.0445]);

        matched.ShouldBe(30 * 30);
        ids.Count.ShouldBe((int)matched);
        ids.Distinct().Count().ShouldBe(ids.Count, "a feature is on two pages");
        ids.ShouldBe(ids.Order().ToList(), "the pages are in the order of the feature ids");
    }

    // A feature whose envelope meets the box but whose geometry does not is neither counted nor on a page, and does
    // not take the place of a match: with COUNT=1 every page holds one match. The pages used to be cut from the
    // envelope candidates, so pages of 1 to 3 came empty or short and the last matches were never read.
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void ThePagesOfABoxWithNearMisses_HoldEveryMatch(int pageSize)
    {
        var (matched, features, pageSizes) = Read(_nearMissGpkg, NearMissLayer, [10.0, 45.0, 11.0, 46.0], pageSize);

        matched.ShouldBe(_nearMissMatches.Count);
        features.Count.ShouldBe((int)matched, "the pages together hold numberMatched features");
        pageSizes.Take(pageSizes.Count - 1).ShouldAllBe(n => n == pageSize, "a page that is not the last is full");
        features.Select(f => f.Id).Distinct().Count().ShouldBe(features.Count, "a feature is on two pages");
        features.Select(f => f.Id).ShouldBe(features.Select(f => f.Id).Order().ToList(), "the pages are in id order");
        features.Select(f => f.N).ShouldBe(_nearMissMatches, "the pages hold the matches and nothing else");
    }

    [Test]
    public void ThePagesOfTheLayer_HoldEachFeatureOnce()
    {
        var (matched, ids) = Pages(null);

        matched.ShouldBe(Side * Side);
        ids.Distinct().Count().ShouldBe(Side * Side);
        ids.ShouldBe(ids.Order().ToList());
    }
}
