using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: a client of OGC API – Features that follows the <c>next</c> links of the items pages reads every
/// feature of a collection once, in id order, with a box or without, and each page says how many features match
/// (<c>numberMatched</c>) and how many it holds (<c>numberReturned</c>), as GDAL's GeoJSON of the page has them. Before,
/// a page had no links and no numbers, so GDAL read the first page and stopped (1,000 of 25,036 features).
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~OgcApiPagingNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class OgcApiPagingNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private const string Collection = "points.geojson";
    private const int Side = 40;

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private string _gpkg = null!;

    // A grid of Side x Side points, written row by row (the ids follow the rows), and a diagonal line whose envelope
    // covers the box below while its geometry passes beside it
    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "ogcapipaging-" + Guid.NewGuid().ToString("N"));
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
        features.Append(",{\"type\":\"Feature\",\"properties\":{\"n\":-1},\"geometry\":{\"type\":\"LineString\"," +
                        "\"coordinates\":[[9.0,45.03],[9.03,45.06]]}}");

        File.WriteAllText(Path.Combine(_root, Collection),
            $"{{\"type\":\"FeatureCollection\",\"features\":[{features}]}}");
        _wrapper.Add(_root, Path.Combine(_root, Collection));
        _wrapper.Build(_root, Collection);
        var build = _wrapper.GetBuildArtifacts(_root, [Collection]).Single().Build.ShouldNotBeNull();
        var artifact = build.Artifacts.Single(a => a.Role == ArtifactRoles.VectorGpkg);
        _gpkg = _wrapper.ResolveBuildFile(_root, build.BuildKey!, artifact.Path).ShouldNotBeNull().Path;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        // libddb keeps the GeoPackages it queried open; on Windows an open file cannot be deleted
        _wrapper.ReleaseConnections(_root);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private OgcApiFeaturesManager Features(HttpContext http)
    {
        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        var datasets = new Mock<IDatasetResolver>();
        datasets.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dataset);
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(dataset, AccessType.Read)).ReturnsAsync(true);
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, dataset.InternalRef)).Returns(Mock.Of<IDDB>());
        var artifacts = new Mock<IBuildArtifactResolver>();
        artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), "h", ArtifactRoles.VectorGpkg, null,
            It.IsAny<string?>())).Returns(_gpkg);
        var layer = new OgcLayerDto
        {
            Name = Collection, Title = Collection, EntryType = EntryType.Vector, EntryPath = Collection,
            EntryHash = "h", InnerLayerName = "points"
        };
        var catalog = new Mock<IOgcLayerCatalog>();
        catalog.Setup(c => c.ResolveAsync(Org, Ds, Collection, It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(layer);

        var context = new HttpContextAccessor { HttpContext = http };
        return new OgcApiFeaturesManager(new OgcManagerDependencies(
            new DatasetAccessResolver(datasets.Object, auth.Object, ddbManager.Object, TestPaths.Policy),
            artifacts.Object, _wrapper, catalog.Object, TestCaches.Records(), context,
            TestPorts.Urls(accessor: context)), NullLogger<OgcApiFeaturesManager>.Instance);
    }

    // The page the URL names, as the controller reads its parameters
    private async Task<JsonObject> PageAsync(string url)
    {
        var uri = new Uri(url);
        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Get;
        http.Request.Scheme = uri.Scheme;
        http.Request.Host = new HostString(uri.Authority);
        http.Request.Path = uri.AbsolutePath;
        http.Request.QueryString = new QueryString(uri.Query);
        var q = http.Request.Query;
        var keys = OgcApiFeaturesConformance.Paging;
        var bbox = OgcRequestParser.GetValue(q, "bbox") is { } box
            ? OgcRequestParser.ParseBbox(box, "CRS:84").Bbox
            : null;
        var json = await Features(http).GetItemsAsync(Org, Ds, Collection, bbox,
            OgcPaging.Count(keys.Count, OgcRequestParser.GetValue(q, keys.Count)),
            OgcPaging.Start(keys.Start, OgcRequestParser.GetValue(q, keys.Start)));
        return JsonNode.Parse(json)!.AsObject();
    }

    // Every page, from the first, following next
    private async Task<(long Matched, List<long> Ids, List<int> PageSizes)> ReadAllAsync(string query)
    {
        var url = "https://registry.test/orgs/org/ds/ds/ogcapi/collections/points.geojson/items" + query;
        var ids = new List<long>();
        var sizes = new List<int>();
        long matched = -1;
        while (url != null)
        {
            var page = await PageAsync(url);
            var features = page["features"]!.AsArray();
            ((long)page["numberReturned"]!).ShouldBe(features.Count);
            matched = (long)page["numberMatched"]!;
            sizes.Add(features.Count);
            ids.AddRange(features.Select(f => (long)f!["id"]!));
            url = page["links"]!.AsArray().FirstOrDefault(l => (string)l!["rel"]! == "next")?["href"]?.GetValue<string>()!;
        }

        return (matched, ids, sizes);
    }

    [TestCase("", 1000)]
    [TestCase("?limit=7", 7)]
    [TestCase("?limit=1000", 1000)]
    public async Task FollowingNext_ReadsEveryFeatureOnce(string query, int pageSize)
    {
        var (matched, ids, sizes) = await ReadAllAsync(query);

        matched.ShouldBe(Side * Side + 1);
        ids.Count.ShouldBe((int)matched);
        ids.Distinct().Count().ShouldBe(ids.Count, "a feature is on two pages");
        ids.ShouldBe(ids.Order().ToList(), "the pages are in the order of the feature ids");
        sizes.Take(sizes.Count - 1).ShouldAllBe(n => n == pageSize, "a page that is not the last is full");
    }

    [TestCase(1)]
    [TestCase(3)]
    [TestCase(250)]
    public async Task FollowingNextInABox_ReadsEveryMatchOnce(int pageSize)
    {
        // Columns and rows 10 to 29: 20 x 20 points; the diagonal's envelope meets the box, its geometry does not
        var (matched, ids, sizes) = await ReadAllAsync(
            FormattableString.Invariant($"?bbox=9.0095,45.0095,9.0295,45.0295&limit={pageSize}"));

        matched.ShouldBe(20 * 20);
        ids.Count.ShouldBe(400);
        ids.Distinct().Count().ShouldBe(400);
        ids.ShouldBe(ids.Order().ToList());
        sizes.Take(sizes.Count - 1).ShouldAllBe(n => n == pageSize);
    }

    [Test]
    public async Task TheLastPage_LinksThePreviousAndNoNext()
    {
        var page = await PageAsync(
            "https://registry.test/orgs/org/ds/ds/ogcapi/collections/points.geojson/items?offset=1600&limit=100");

        ((long)page["numberReturned"]!).ShouldBe(1);
        var rels = page["links"]!.AsArray().Select(l => (string)l!["rel"]!).ToList();
        rels.ShouldBe(["self", "prev"]);
        ((string)page["type"]!).ShouldBe("FeatureCollection");
    }
}
