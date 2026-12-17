using Registry.Web.Test.Support;
using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.Testing;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Data;
using Registry.Web.Models;
using Registry.Web.Services.Objects;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Managers.Wcs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Ogc;
using Shouldly;
using Registry.Web.Services.Caching;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// OGC requests authorize once, WMS GetMap renders are cached on the pixel grid of the
/// request, WMTS tiles share the Registry tile cache and WCS raster probes are cached.
/// </summary>
[TestFixture]
public class OgcRenderCachingTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private static readonly byte[] RenderedPng = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    // EPSG:3857 view of 1024 x 768 px at 0.5 m/px
    private static readonly double[] View = [1000.0, 2000.0, 1512.0, 2384.0];

    private Dataset _dataset = null!;
    private Mock<IDatasetResolver> _utils = null!;
    private Mock<IAuthManager> _auth = null!;
    private Mock<IDdbWrapper> _wrapper = null!;
    private Mock<IDDB> _ddb = null!;
    private Mock<IOgcLayerCatalog> _catalog = null!;
    private Mock<IBuildArtifactResolver> _artifacts = null!;
    private CacheManager _cacheManager = null!;
    private MemoryDistributedCache _cache = null!;
    private DefaultHttpContext _http = null!;

    [SetUp]
    public void SetUp()
    {
        _resolver = null;
        _dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        _utils = new Mock<IDatasetResolver>();
        _utils.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(_dataset);
        _auth = new Mock<IAuthManager>();
        _auth.Setup(a => a.RequestAccess(_dataset, AccessType.Read)).ReturnsAsync(true);

        _ddb = new Mock<IDDB>();
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, _dataset.InternalRef)).Returns(_ddb.Object);

        _artifacts = new Mock<IBuildArtifactResolver>();
        _artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), It.IsAny<string>(), ArtifactRoles.RasterCog, null,
            It.IsAny<string?>())).Returns("/data/cog.tif");

        _catalog = new Mock<IOgcLayerCatalog>();
        _catalog.Setup(c => c.ResolveAsync(Org, Ds, "ortho", null, false)).ReturnsAsync(new OgcLayerDto
        {
            Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1"
        });

        _wrapper = new Mock<IDdbWrapper>();
        _wrapper.Setup(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
                It.IsAny<uint?>()))
            .Returns(RenderedPng);

        _cache = new MemoryDistributedCache(Microsoft.Extensions.Options.Options.Create(new MemoryDistributedCacheOptions()));
        _cacheManager = new CacheManager(_cache, NullLogger<CacheManager>.Instance,
            new NullCacheKeyScanner(NullLogger<NullCacheKeyScanner>.Instance));
        _cacheManager.Register(MagicStrings.OgcRenderCacheSeed, CacheProviderFactories.CreatePassThroughProvider(),
            TimeSpan.FromMinutes(10));
        _cacheManager.Register(MagicStrings.TileCacheSeed, CacheProviderFactories.CreateTileProvider(),
            TimeSpan.FromMinutes(10));

        _http = new DefaultHttpContext();
        _ddbManager = ddbManager;
    }

    private Mock<IDdbManager> _ddbManager = null!;

    // One per test (a request scope): the filter and the managers of a request share its grants
    private IDatasetAccessResolver? _resolver;
    private IDatasetAccessResolver Resolver => _resolver ??= new DatasetAccessResolver(_utils.Object, _auth.Object, _ddbManager.Object, TestPaths.Policy);

    private OgcManagerDependencies Dependencies(IRecordCache records, HttpContext? http = null)
    {
        var context = new HttpContextAccessor { HttpContext = http };
        return new(Resolver, _artifacts.Object, _wrapper.Object, _catalog.Object, records, context,
            TestPorts.Urls(accessor: context));
    }

    private WmsManager CreateWms() => new(Dependencies(TestCaches.Records(_cache), _http),
        NullLogger<WmsManager>.Instance, _cacheManager, Mock.Of<IRasterIndexCatalog>());

    private static Task<byte[]> GetMap(WmsManager wms, double[] bbox, string format = "image/png", bool transparent = true) =>
        wms.GetMapAsync(Org, Ds, ["ortho"], [""], bbox, "EPSG:3857", 1024, 768, format, null, transparent);

    private int NativeRenders() => _wrapper.Invocations.Count(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));

    private static double[] Shift(double[] bbox, double dx, double dy) =>
        [bbox[0] + dx, bbox[1] + dy, bbox[2] + dx, bbox[3] + dy];

    [Test]
    public async Task GetMap_SameSnappedBbox_ServedFromCache()
    {
        var wms = CreateWms();

        var first = await GetMap(wms, View);
        var again = await GetMap(wms, View);
        var jittered = await GetMap(wms, Shift(View, 0.1, -0.1)); // 0.2 px at 0.5 m/px

        NativeRenders().ShouldBe(1);
        first.ShouldBe(RenderedPng, "a single transparent PNG layer is the native render, not re-encoded");
        again.ShouldBe(first);
        jittered.ShouldBe(first);
    }

    [Test]
    public async Task GetMap_PannedView_RendersAgain()
    {
        var wms = CreateWms();
        await GetMap(wms, View);
        await GetMap(wms, Shift(View, 10, 0)); // 20 px
        await GetMap(wms, View);

        NativeRenders().ShouldBe(2);
    }

    [Test]
    public async Task GetMap_RendersTheSnappedBbox()
    {
        var wms = CreateWms();
        await GetMap(wms, Shift(View, 0.1, 0.1));

        var rendered = _wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion))
            .Arguments[1].ShouldBeOfType<double[]>();
        for (var i = 0; i < 4; i++)
            Math.Abs(rendered[i] - View[i]).ShouldBeLessThan(1e-6, "snapped to the 0.5 m grid");
    }

    [Test]
    public async Task GetMap_FailedLayer_IsNotCached()
    {
        _wrapper.SetupSequence(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
                It.IsAny<uint?>()))
            .Throws(new InvalidOperationException("warp failed")) // native single-layer render
            .Returns(RenderedPng);
        // The composite the failed render falls back to reads the pixels of the layer: they fail too
        _wrapper.Setup(w => w.RenderRasterRegionPixels(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<RasterPixelsReader>()))
            .Throws(new InvalidOperationException("warp failed"));
        var wms = CreateWms();

        var degraded = await GetMap(wms, View);
        degraded.ShouldNotBeEmpty("GetMap still answers with an image");
        var recovered = await GetMap(wms, View);
        var cached = await GetMap(wms, View);

        recovered.ShouldBe(RenderedPng);
        cached.ShouldBe(RenderedPng);
        NativeRenders().ShouldBe(2);
        _wrapper.Invocations.Count(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegionPixels)).ShouldBe(1);
    }

    [Test]
    public async Task OgcRequest_AuthorizesOnce()
    {
        var routeData = new RouteData();
        routeData.Values["orgSlug"] = Org;
        routeData.Values["dsSlug"] = Ds;
        var filterContext = new AuthorizationFilterContext(new ActionContext(_http, routeData, new ActionDescriptor()),
            new List<IFilterMetadata>());

        await new OgcAuthorizationFilter(Resolver, NullLogger<OgcAuthorizationFilter>.Instance).OnAuthorizationAsync(filterContext);
        filterContext.Result.ShouldBeNull();
        await GetMap(CreateWms(), View);

        _auth.Verify(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()), Times.Once);
        _utils.Verify(u => u.GetDatasetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Manager_OutsideAnAuthorizedRequest_ChecksAccess()
    {
        _auth.Setup(a => a.RequestAccess(_dataset, AccessType.Read)).ReturnsAsync(false);
        // GetMap answers with its fallback image; the point is that nothing is rendered
        await GetMap(CreateWms(), View);
        _auth.Verify(a => a.RequestAccess(_dataset, AccessType.Read), Times.Once);
        NativeRenders().ShouldBe(0);
    }

    [Test]
    public async Task Wmts_GetTile_UsesSharedTileCache()
    {
        var layer = new OgcLayerDto { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };
        const string cog = "/data/ortho-cog.tif";
        _ddb.Setup(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png")).Returns(RenderedPng);
        var source = new OgcRasterTileSource(_cacheManager);

        (await source.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 42, 18, 5, 7, TileFormat.Png)).ShouldBe(RenderedPng);
        (await source.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 42, 18, 5, 7, TileFormat.Png)).ShouldBe(RenderedPng);

        _ddb.Verify(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png"), Times.Once);
        // Stored under the tile seed and the dataset category, so dataset invalidation clears it
        (await _cache.GetAsync(TileKey("h1", 42, 18, 5, 7, false, TileFormat.Png))).ShouldBe(RenderedPng);
    }

    // The same hash and tile, a COG a rebuild has rewritten (another write time): the tile is rendered from the new file
    [Test]
    public async Task Wmts_GetTile_OfARewrittenCogWithTheSameHash_RendersAgain()
    {
        var layer = new OgcLayerDto { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };
        const string cog = "/data/ortho-cog.tif";
        _ddb.Setup(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png")).Returns(RenderedPng);
        var source = new OgcRasterTileSource(_cacheManager);

        await source.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 1, 18, 5, 7, TileFormat.Png);
        await source.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 1, 18, 5, 7, TileFormat.Png);
        _ddb.Verify(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png"), Times.Once);

        await source.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 2, 18, 5, 7, TileFormat.Png);
        _ddb.Verify(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png"), Times.Exactly(2));
    }

    // A tile of the matrix beyond the raster (libddb's "Out of bounds", wrapped by the index adapter) is answered with the
    // fallback tile as before, and neither the tile cache nor the WMTS service log it as an error: it is ordinary
    [Test]
    public async Task Wmts_GetTile_OutsideTheRaster_IsTheFallbackTile_WithoutAnErrorLog()
    {
        var cacheLog = new CapturingLogger<CacheManager>();
        var cacheManager = new CacheManager(_cache, cacheLog, new NullCacheKeyScanner(NullLogger<NullCacheKeyScanner>.Instance));
        cacheManager.Register(MagicStrings.TileCacheSeed, CacheProviderFactories.CreateTileProvider(),
            TimeSpan.FromMinutes(10));
        _ddb.Setup(d => d.GenerateTile(It.IsAny<string>(), 18, 5, 7, false, "h1", "png"))
            .Throws(new InvalidOperationException("Cannot generate tile of 'cog.tif' (format=png)",
                new DdbException("Out of bounds")));
        var wmtsLog = new CapturingLogger<WmtsManager>();
        var wmts = new WmtsManager(Dependencies(TestCaches.Records(_cache), _http), wmtsLog,
            new OgcRasterTileSource(cacheManager));

        var tile = await wmts.GetTileAsync(Org, Ds, "ortho", WmtsConformance.DefaultStyle,
            WmtsConformance.DefaultTileMatrixSet, 18, 5, 7, "image/png");

        tile.ShouldNotBeEmpty();
        _ddb.Verify(d => d.GenerateTile(It.IsAny<string>(), 18, 5, 7, false, "h1", "png"), Times.Once);
        wmtsLog.Count(Microsoft.Extensions.Logging.LogLevel.Error).ShouldBe(0);
        cacheLog.Count(Microsoft.Extensions.Logging.LogLevel.Error).ShouldBe(0);
    }

    // The key of a plain tile in the shared tile cache: hash, version, x, y, z, retina, media type
    private static string TileKey(string hash, long version, int z, int x, int y, bool retina, TileFormat format) =>
        $":{MagicStrings.TileCacheSeed}:{Org}/{Ds}:{hash}-{version}-{x}-{y}-{z}-{retina}-{format.MediaType}";

    // The Registry tile endpoint and the OGC services read the COG through one key: a tile of the endpoint is a hit of WMTS
    [Test]
    public async Task TheTileEndpointAndWmts_ShareTheEntryOfAnUnchangedCog()
    {
        var layer = OrthoLayer;
        const string cog = ".ddb/build/h1/cog/cog.tif";
        _ddb.Setup(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png")).Returns(RenderedPng);
        var sourceFile = new OgcRasterTileSource(_cacheManager);
        var obj = OrthoObject() with { SourceVersion = 42 };

        await PlainTileCache.GetAsync(_cacheManager, NativeWorkGate.Default, Org, Ds, _ddb.Object, obj.SourcePath,
            obj.Hash, obj.SourceVersion, 18, 5, 7, false, TileFormat.Png, default);
        await sourceFile.GetTileAsync(Org, Ds, _ddb.Object, layer, cog, 42, 18, 5, 7, TileFormat.Png);

        _ddb.Verify(d => d.GenerateTile(cog, 18, 5, 7, false, "h1", "png"), Times.Once);
    }

    // The COG of a layer is rewritten by a rebuild under the same hash: the GetMap of the same view renders it again
    [Test]
    public async Task GetMap_OfARewrittenCogWithTheSameHash_RendersAgain()
    {
        long version = 1;
        _artifacts.Setup(a => a.GetFileVersion("/data/cog.tif")).Returns(() => version);
        var wms = CreateWms();

        await GetMap(wms, View);
        await GetMap(wms, View);
        NativeRenders().ShouldBe(1);

        version = 2;
        await GetMap(wms, View);
        NativeRenders().ShouldBe(2);
    }

    private static readonly OgcLayerDto OrthoLayer =
        new() { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };

    // What the tile endpoint resolves for the same entry: its hash and the COG of its build, relative to the dataset
    private ReadableObject OrthoObject() =>
        new(Org, Ds, "ortho.tif", "h1", ".ddb/build/h1/cog/cog.tif", _ddb.Object);

    private IObjectRenderService Renders() =>
        new ObjectServicesBuilder(TestDb.CreateContext<RegistryContext>()).WithCacheManager(_cacheManager).Build().Renders;

    private void RenderAnyPlainTile() =>
        _ddb.Setup(d => d.GenerateTile(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>())).Returns(RenderedPng);

    private int PlainTileRenders() => _ddb.Invocations.Count(i => i.Method.Name == nameof(IDDB.GenerateTile));

    // The tile endpoint and the OGC services (WMTS, OGC API Tiles) number the rows of a tile alike (from the top) and
    // pass them to libddb unchanged: the same tile asked through both is one cache entry and one render, at the
    // corners of a zoom level too
    [TestCase(0, 0, 0, "png")]
    [TestCase(1, 0, 1, "png")]
    [TestCase(1, 1, 0, "jpg")]
    [TestCase(18, 5, 7, "png")]
    [TestCase(18, 262143, 262143, "jpg")]
    [TestCase(18, 0, 262143, "png")]
    public async Task APlainTile_ThroughTheTileEndpointAndAnOgcService_IsRenderedAndCachedOnce(int z, int x, int y,
        string extension)
    {
        var format = TileFormat.FromExtension(extension);
        RenderAnyPlainTile();

        var endpoint = await Renders().GenerateTileDataAsync(OrthoObject(), z, x, y, retina: false, format);
        var ogc = await new OgcRasterTileSource(_cacheManager).GetTileAsync(Org, Ds, _ddb.Object, OrthoLayer,
            "/data/ortho-cog.tif", 0, z, x, y, format);

        ogc.ShouldBe(endpoint.Data);
        PlainTileRenders().ShouldBe(1);
        _ddb.Verify(d => d.GenerateTile(It.IsAny<string>(), z, x, y, false, "h1", format.DdbName), Times.Once);
        (await _cache.GetAsync(TileKey("h1", 0, z, x, y, false, format))).ShouldBe(RenderedPng);
    }

    [Test]
    public async Task APlainTile_ThroughAnOgcServiceFirst_IsServedToTheTileEndpointFromTheCache()
    {
        RenderAnyPlainTile();

        await new OgcRasterTileSource(_cacheManager).GetTileAsync(Org, Ds, _ddb.Object, OrthoLayer,
            "/data/ortho-cog.tif", 0, 18, 5, 7, TileFormat.Jpeg);
        var endpoint = await Renders().GenerateTileDataAsync(OrthoObject(), 18, 5, 7, retina: false, TileFormat.Jpeg);

        endpoint.Data.ShouldBe(RenderedPng);
        endpoint.ContentType.ShouldBe("image/jpeg");
        PlainTileRenders().ShouldBe(1);
    }

    // What the key keeps apart stays apart: a retina tile (512 px, which no OGC service asks for), another format, the
    // other row of the same column (no flip of the row makes two tiles one)
    [Test]
    public async Task TilesThatDiffer_InRetina_FormatOrRow_AreSeparateEntries()
    {
        RenderAnyPlainTile();
        var renders = Renders();
        var ogc = new OgcRasterTileSource(_cacheManager);

        await ogc.GetTileAsync(Org, Ds, _ddb.Object, OrthoLayer, "/data/ortho-cog.tif", 0, 1, 0, 0, TileFormat.Png);
        await renders.GenerateTileDataAsync(OrthoObject(), 1, 0, 0, retina: true, TileFormat.Png);
        await ogc.GetTileAsync(Org, Ds, _ddb.Object, OrthoLayer, "/data/ortho-cog.tif", 0, 1, 0, 0, TileFormat.Jpeg);
        await renders.GenerateTileDataAsync(OrthoObject(), 1, 0, 1, retina: false, TileFormat.Png);

        PlainTileRenders().ShouldBe(4);
        foreach (var (y, retina, format) in new[]
                 {
                     (0, false, TileFormat.Png), (0, true, TileFormat.Png), (0, false, TileFormat.Jpeg),
                     (1, false, TileFormat.Png)
                 })
            (await _cache.GetAsync(TileKey("h1", 0, 1, 0, y, retina, format))).ShouldNotBeNull();
    }

    [Test]
    public async Task TileProvider_DoesNotReencode()
    {
        byte[] webp = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P'];
        var provider = CacheProviderFactories.CreateTileProvider();
        (await provider(["h1", 1, 2, 3, false, new Func<CancellationToken, Task<byte[]>>(_ => Task.FromResult(webp))],
            CancellationToken.None)).ShouldBe(webp);
    }

    [Test]
    public async Task Wcs_ProbeRaster_IsCachedPerContent()
    {
        _wrapper.Setup(w => w.GetRasterInfo("/data/cog.tif"))
            .Returns("{\"width\":2516,\"height\":1956,\"bandCount\":4,\"crs\":\"EPSG:32630\",\"bands\":[{\"name\":\"red\"}]}");
        var svc = CreateWcs(TestCaches.Records(_cache));
        var layer = new OgcLayerDto { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };

        var first = await svc.ProbeRasterAsync(_ddb.Object, layer);
        var second = await svc.ProbeRasterAsync(_ddb.Object, layer);

        first.Width.ShouldBe(2516);
        second.Width.ShouldBe(2516);
        second.BandNames.ShouldBe(["red"]);
        _wrapper.Verify(w => w.GetRasterInfo(It.IsAny<string>()), Times.Once);
    }

    private WcsCoverageService CreateWcs(IRecordCache records) => new(Dependencies(records),
        new RasterInfoCache(_wrapper.Object, records),
        Microsoft.Extensions.Options.Options.Create(new Registry.Web.Models.Configuration.DownloadOptions()),
        NullLogger<WcsCoverageService>.Instance);

    // WMS (the spectral indices) and WCS (size, bands) read the same libddb document of a raster
    [TestCase(true, TestName = "Wms_AndWcs_ShareOneNativeRasterInfoRead_WmsFirst")]
    [TestCase(false, TestName = "Wms_AndWcs_ShareOneNativeRasterInfoRead_WcsFirst")]
    public async Task Wms_AndWcs_ShareOneNativeRasterInfoRead(bool wmsFirst)
    {
        _wrapper.Setup(w => w.GetRasterInfo("/data/cog.tif")).Returns(FakeDdbWrapper.RasterInfo("NDVI", "NDRE"));
        var layer = new OgcLayerDto { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };
        var source = new RasterSource("/data/cog.tif", ArtifactRoles.RasterCog);

        // Each request has its own services over the same cache, as the host's scopes do
        async Task<IReadOnlyList<string>> Styles() => await new RasterIndexCatalog(
            new RasterInfoCache(_wrapper.Object, TestCaches.Records(_cache)), NullLogger<RasterIndexCatalog>.Instance)
            .GetAsync("h1", source);
        async Task<WcsRasterInfo> Probe() => await CreateWcs(TestCaches.Records(_cache)).ProbeRasterAsync(_ddb.Object, layer);

        IReadOnlyList<string> styles;
        WcsRasterInfo probe;
        if (wmsFirst)
        {
            styles = await Styles();
            probe = await Probe();
        }
        else
        {
            probe = await Probe();
            styles = await Styles();
        }

        styles.ShouldBe(["NDVI", "NDRE"]);
        probe.Width.ShouldBeGreaterThan(0);
        probe.BandCount.ShouldBeGreaterThan(0);
        _wrapper.Verify(w => w.GetRasterInfo(It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task Wcs_ProbeOfAFailedRead_IsEmptyAndTheNextProbeReadsAgain()
    {
        var calls = 0;
        _wrapper.Setup(w => w.GetRasterInfo("/data/cog.tif")).Returns(() =>
            ++calls == 1 ? throw new DdbRetryableException("the disk is full") : FakeDdbWrapper.RasterInfo());
        var svc = CreateWcs(TestCaches.Records(_cache));
        var layer = new OgcLayerDto { Name = "ortho", EntryType = EntryType.GeoRaster, EntryPath = "ortho.tif", EntryHash = "h1" };

        (await svc.ProbeRasterAsync(_ddb.Object, layer)).ShouldBeSameAs(WcsRasterInfo.Empty);
        (await svc.ProbeRasterAsync(_ddb.Object, layer)).Width.ShouldBeGreaterThan(0);
        (await svc.ProbeRasterAsync(_ddb.Object, layer)).Width.ShouldBeGreaterThan(0);

        calls.ShouldBe(2, "the failure is not kept; the document that followed is");
    }
}

/// <summary>Pure tests of the GetMap render cache key.</summary>
[TestFixture]
public class WmsRenderKeyTests
{
    private static readonly double[] View = [1000.0, 2000.0, 1512.0, 2384.0]; // 0.5 m/px at 1024 x 768
    private static readonly (string, long, string)[] Layers = [("h1", 1L, "")];

    private static WmsRenderKey Key(double[] bbox, int width = 1024, int height = 768, string format = "image/png",
        (string, long, string)[]? layers = null, string crs = "EPSG:3857") =>
        WmsRenderKey.Build(bbox, crs, width, height, format, true, null, layers ?? Layers);

    private static double[] Shift(double[] bbox, double dx, double dy) =>
        [bbox[0] + dx, bbox[1] + dy, bbox[2] + dx, bbox[3] + dy];

    [TestCase(0.0, 0.0)]
    [TestCase(0.2, -0.2)]
    [TestCase(-0.24, 0.24)]
    [TestCase(1e-9, -1e-9)]
    public void GetMap_QuantisationStableUnderJitter(double dx, double dy)
    {
        var jittered = Key(Shift(View, dx, dy));
        jittered.Key.ShouldBe(Key(View).Key);
        jittered.Bbox.ShouldBe(Key(View).Bbox);
    }

    [Test]
    public void SnappedBbox_IsWithinHalfAPixel()
    {
        var requested = Shift(View, 0.2, 0.13);
        var key = Key(requested);
        for (var i = 0; i < 4; i++)
            Math.Abs(key.Bbox[i] - requested[i]).ShouldBeLessThanOrEqualTo(0.25 + 1e-9);
    }

    [Test]
    public void DifferentRequests_HaveDifferentKeys()
    {
        var keys = new[]
        {
            Key(View).Key,
            Key(Shift(View, 1, 0)).Key,          // two pixels
            Key(View, 512, 384).Key,             // another resolution
            Key(View, format: "image/jpeg").Key,
            Key(View, layers: [("h2", 1L, "")]).Key, // another raster
            Key(View, layers: [("h1", 2L, "")]).Key, // the COG of the raster rewritten by a rebuild
            Key(View, layers: [("h1", 1L, "NDVI")]).Key,
            Key(View, crs: "EPSG:4326").Key
        };
        keys.Distinct().Count().ShouldBe(keys.Length);
    }
}
