using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Managers.Wcs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A dataset with one built raster (<c>ortho.tif</c>, 6272 x 5120 pixels over the degree [10, 40, 11, 41]) behind the
/// real OGC layer catalog, managers and WCS handlers: the contract tests of the OGC services (FR-XC-31) read what GetCapabilities
/// and DescribeCoverage say and request what they offer.
/// </summary>
internal sealed class OgcContractWorld
{
    public const string Org = "org";
    public const string Ds = "ds";
    public const string Layer = "ortho.tif";
    public const int NativeWidth = 6272;
    public const int NativeHeight = 5120;
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
    public static readonly byte[] Tiff = [0x49, 0x49, 0x2A, 0x00, 9, 9];

    public Mock<IDdbWrapper> Wrapper { get; } = new();
    public Mock<IDDB> Ddb { get; } = new();
    public OgcManagerDependencies Dependencies { get; }
    public RasterInfoCache RasterInfo { get; }
    public IRecordCache Records { get; }

    /// <summary>
    /// What the shared computations of <see cref="Records"/> run on in their own scope: the layer catalog and the managers
    /// the world builds (the last one of each type); add a manager built otherwise.
    /// </summary>
    public TestScopes Scopes { get; } = new();

    public DefaultHttpContext Http { get; } = new();

    /// <summary>The host options of the services: no external URL override unless a test sets one.</summary>
    public HttpHostOptions Host { get; } = new();

    /// <param name="rasterPaths">The built rasters of the dataset (<see cref="Layer"/> when none is given), each over
    /// the same degree; the index lists a folder's entries only, as the real one does.</param>
    /// <param name="vectorPaths">The built vectors of the dataset (none when not given): one inner layer each,
    /// <c>roads</c>, and the vector tile of any tile index (<see cref="Mvt"/>).</param>
    /// <param name="footprint">Whether the entries have a footprint (the degree [10, 40, 11, 41]) in the index: an entry
    /// whose extent is not known has none.</param>
    public OgcContractWorld(IReadOnlyCollection<string>? rasterPaths = null, IReadOnlyCollection<string>? vectorPaths = null,
        bool footprint = true)
    {
        rasterPaths = rasterPaths is { Count: > 0 } ? rasterPaths : vectorPaths is { Count: > 0 } ? [] : [Layer];
        vectorPaths ??= [];

        Http.Request.Scheme = "https";
        Http.Request.Host = new HostString("registry.test");

        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        var utils = new Mock<IDatasetResolver>();
        utils.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dataset);
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.RequestAccess(dataset, AccessType.Read)).ReturnsAsync(true);

        JsonElement? polygon = footprint
            ? JsonDocument.Parse(
                "{\"type\":\"Polygon\",\"coordinates\":[[[10,40],[11,40],[11,41],[10,41],[10,40]]]}").RootElement
            : null;
        var entries = rasterPaths.Select(path => new Entry
        {
            Path = path,
            Hash = HashOf(path),
            Type = EntryType.GeoRaster,
            PolygonGeometry = polygon
        }).Concat(vectorPaths.Select(path => new Entry
        {
            Path = path,
            Hash = HashOf(path),
            Type = EntryType.Vector,
            PolygonGeometry = polygon
        })).ToList();
        Ddb.Setup(d => d.Find(It.IsAny<EntryQuery>())).Returns((EntryQuery q) => entries
            .Where(e => string.IsNullOrEmpty(q.Path) || e.Path.StartsWith(q.Path.TrimEnd('/') + "/", StringComparison.Ordinal))
            .ToList());
        Ddb.Setup(d => d.GenerateTile(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Png);
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, dataset.InternalRef)).Returns(Ddb.Object);

        var artifacts = new Mock<IBuildArtifactResolver>();
        foreach (var path in rasterPaths)
            artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), HashOf(path), ArtifactRoles.RasterCog, null,
                It.IsAny<string?>())).Returns(path == Layer ? "/data/ortho-cog.tif" : $"/data/{HashOf(path)}-cog.tif");

        foreach (var path in vectorPaths)
        {
            artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), HashOf(path), ArtifactRoles.VectorGpkg, null,
                It.IsAny<string?>())).Returns($"/data/{HashOf(path)}.gpkg");
            artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), HashOf(path), ArtifactRoles.VectorMvt,
                It.IsAny<string?>(), It.IsAny<string?>())).Returns(MvtFile);
            Wrapper.Setup(w => w.DescribeVector($"/data/{HashOf(path)}.gpkg")).Returns(
                "{\"layers\":[{\"name\":\"roads\",\"geometryType\":\"LineString\",\"srs\":\"EPSG:4326\"," +
                "\"extent\":[10,40,11,41]}]}");
            Wrapper.Setup(w => w.QueryVector($"/data/{HashOf(path)}.gpkg", It.IsAny<VectorQuery>()))
                .Returns((string _, VectorQuery q) => VectorPage(q));
            Wrapper.Setup(w => w.CountVector($"/data/{HashOf(path)}.gpkg", It.IsAny<VectorQuery>()))
                .Returns(VectorFeatureCount);
        }

        Wrapper.Setup(w => w.GetRasterInfo(It.IsAny<string>())).Returns(
            $"{{\"width\":{NativeWidth},\"height\":{NativeHeight},\"bandCount\":3,\"crs\":\"EPSG:32615\"," +
            "\"bands\":[{\"name\":\"red\"},{\"name\":\"green\"},{\"name\":\"blue\"}]}");
        Wrapper.Setup(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(),
            It.IsAny<int[]?>(), It.IsAny<string?>(), It.IsAny<uint?>())).Returns(Tiff);

        IDistributedCache store = TestCaches.MemoryStore();
        Records = TestCaches.Records(store, Scopes);
        var catalog = Scopes.Add(new OgcLayerCatalog(ddbManager.Object, utils.Object, Records, artifacts.Object,
            Wrapper.Object, TestCaches.OgcKeys(store), NullLogger<OgcLayerCatalog>.Instance));
        var context = new HttpContextAccessor { HttpContext = Http };
        Dependencies = new OgcManagerDependencies(
            new DatasetAccessResolver(utils.Object, auth.Object, ddbManager.Object, TestPaths.Policy),
            artifacts.Object, Wrapper.Object, catalog, Records, context,
            TestPorts.Urls(Microsoft.Extensions.Options.Options.Create(Host), context));
        RasterInfo = new RasterInfoCache(Wrapper.Object, Records);
    }

    /// <summary>The features of each vector layer: ids 1 to this number.</summary>
    public const int VectorFeatureCount = 25;

    /// <summary>
    /// The page of features DroneDB writes for <paramref name="query"/> of a vector layer, as GDAL's GeoJSON driver
    /// writes it: <see cref="VectorFeatureCount"/> features, ids from 1, paged by the start index and the count (those of its ids when it names ids).
    /// </summary>
    public static string VectorPage(VectorQuery query)
    {
        var ids = (query.Fids != null
                ? query.Fids.Where(id => id is >= 1 and <= VectorFeatureCount).Select(id => (int)id)
                : Enumerable.Range(1, VectorFeatureCount))
            .Skip(query.StartIndex).Take(query.MaxFeatures);
        return "{\n\"type\": \"FeatureCollection\",\n\"name\": \"roads\",\n\"features\": [\n" +
               string.Join(",\n", ids.Select(id =>
                   $"{{ \"type\": \"Feature\", \"id\": {id}, \"properties\": {{ \"name\": \"road {id}\" }}, " +
                   "\"geometry\": { \"type\": \"LineString\", \"coordinates\": [ [ 10.1, 40.1 ], [ 10.2, 40.2 ] ] } }")) +
               "\n]\n}\n";
    }

    /// <summary>The bytes of the vector tile the world serves for a vector layer.</summary>
    public static readonly byte[] Mvt = [0x1A, 0x03, 1, 2, 3];

    private static readonly string MvtFile = WriteMvt();

    private static string WriteMvt()
    {
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ogc-contract-{Guid.NewGuid():N}.pbf");
        System.IO.File.WriteAllBytes(file, Mvt);
        return file;
    }

    private static string HashOf(string path) => path == Layer ? "hash-ortho" : $"hash-{path}";

    public WmtsManager Wmts() => Scopes.Add(new WmtsManager(Dependencies, NullLogger<WmtsManager>.Instance,
        new OgcRasterTileSource(NewCacheManager())));

    /// <param name="logger">What the manager logs (none when not given).</param>
    /// <param name="cacheLogger">What its render cache logs (none when not given).</param>
    public WmsManager Wms(Microsoft.Extensions.Logging.ILogger<WmsManager>? logger = null,
        Microsoft.Extensions.Logging.ILogger<CacheManager>? cacheLogger = null) =>
        Scopes.Add(new WmsManager(Dependencies, logger ?? NullLogger<WmsManager>.Instance, NewCacheManager(cacheLogger),
            new RasterIndexCatalog(RasterInfo, NullLogger<RasterIndexCatalog>.Instance)));

    public WcsCoverageService WcsService(int? maxPixels = null) => Scopes.Add(new WcsCoverageService(Dependencies,
        RasterInfo, Microsoft.Extensions.Options.Options.Create(maxPixels is { } max
            ? new DownloadOptions { MaxWcsCoverageSizePixels = max }
            : new DownloadOptions()), NullLogger<WcsCoverageService>.Instance));

    public WcsManager Wcs(int? maxPixels = null)
    {
        var service = WcsService(maxPixels);
        return new WcsManager([
            new WcsProtocol10Handler(service),
            new WcsProtocol11Handler(service),
            new WcsProtocol20Handler(service)
        ]);
    }

    private static CacheManager NewCacheManager(Microsoft.Extensions.Logging.ILogger<CacheManager>? logger = null)
    {
        IDistributedCache store = TestCaches.MemoryStore();
        var cacheManager = new CacheManager(store, logger ?? NullLogger<CacheManager>.Instance,
            new NullCacheKeyScanner(NullLogger<NullCacheKeyScanner>.Instance));
        cacheManager.Register(MagicStrings.OgcRenderCacheSeed, CacheProviderFactories.CreatePassThroughProvider(),
            TimeSpan.FromMinutes(10));
        cacheManager.Register(MagicStrings.TileCacheSeed, CacheProviderFactories.CreatePassThroughProvider(),
            TimeSpan.FromMinutes(10));
        return cacheManager;
    }
}
