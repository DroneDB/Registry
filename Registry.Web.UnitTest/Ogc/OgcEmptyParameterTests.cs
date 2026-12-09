using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A parameter of an OGC request named with an empty value (<c>WIDTH=</c>, <c>RESULTTYPE=</c>, <c>FORMAT=</c>) is a
/// value that the parameter does not take: 400 InvalidParameterValue with the parameter as locator, in every service,
/// before anything is read or drawn. It was read as missing and served with the default the client did not ask for
/// (<c>WIDTH=</c> drew a 256-pixel image, <c>RESULTTYPE=</c> returned the features). A parameter the request does not
/// name keeps its default. A size of WCS 1.0 below 0 is refused like any other value out of its range (it was served as
/// 0, the size of the coverage).
/// </summary>
[TestFixture]
public class OgcEmptyParameterTests
{
    private const string Org = OgcContractWorld.Org;
    private const string Ds = OgcContractWorld.Ds;
    private const string Layer = OgcContractWorld.Layer;

    // The pairs, with each key of `replaced` given that value instead (or added)
    private static QueryCollection Query(IEnumerable<(string Key, string Value)> pairs,
        params (string Key, string Value)[] replaced)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
            values[key] = StringValues.Concat(values.GetValueOrDefault(key), value);
        foreach (var (key, value) in replaced)
            values[key] = value;
        return new QueryCollection(values);
    }

    private static string QueryString(QueryCollection query) =>
        "?" + string.Join("&", query.SelectMany(p => p.Value.Select(v => $"{p.Key}={Uri.EscapeDataString(v ?? "")}")));

    private static void ShouldBeAnEmptyValue(OgcException ex, string locator)
    {
        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(locator);
        ex.Message.ShouldBe($"Parameter '{locator}' has an empty value");
    }

    private static void ShouldHaveDrawnNothing(OgcContractWorld world) =>
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name.StartsWith("Render", StringComparison.Ordinal));

    // ---- WMS ----

    private static readonly (string, string)[] GetMap130 =
    [
        ("SERVICE", "WMS"), ("REQUEST", "GetMap"), ("VERSION", "1.3.0"), ("LAYERS", Layer), ("STYLES", ""),
        ("FORMAT", "image/png"), ("CRS", "EPSG:4326"), ("BBOX", "40.3,10.4,40.45,10.6"), ("WIDTH", "300"),
        ("HEIGHT", "200")
    ];

    private static readonly (string, string)[] GetFeatureInfo130 =
    [
        ("SERVICE", "WMS"), ("REQUEST", "GetFeatureInfo"), ("VERSION", "1.3.0"), ("QUERY_LAYERS", Layer),
        ("LAYERS", Layer), ("CRS", "CRS:84"), ("BBOX", "10,40,11,41"), ("WIDTH", "100"), ("HEIGHT", "100"),
        ("I", "50"), ("J", "50"), ("INFO_FORMAT", "application/json")
    ];

    private static async Task<IActionResult> Wms(OgcContractWorld world, QueryCollection query)
    {
        world.Http.Request.QueryString = new QueryString(QueryString(query));
        var controller = new WmsController(world.Wms())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(Org, Ds, CancellationToken.None);
    }

    [TestCase("WIDTH")]
    [TestCase("HEIGHT")]
    [TestCase("FORMAT")]
    [TestCase("CRS")]
    [TestCase("BBOX")]
    [TestCase("BGCOLOR")]
    [TestCase("TRANSPARENT")]
    public async Task WmsGetMap_AnEmptyValue_IsRefused_NotDrawnWithTheDefault(string key)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, Query(GetMap130, (key, ""))));

        ShouldBeAnEmptyValue(ex, key);
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task WmsGetMap111_AnEmptySrs_IsRefused()
    {
        var world = new OgcContractWorld();
        var query = Query(GetMap130.Where(p => p.Item1 != "CRS"), ("VERSION", "1.1.1"), ("SRS", " "),
            ("BBOX", "10.4,40.3,10.6,40.45"));

        ShouldBeAnEmptyValue(await Should.ThrowAsync<OgcException>(() => Wms(world, query)), "SRS");
    }

    [TestCase("INFO_FORMAT")]
    [TestCase("I")]
    [TestCase("WIDTH")]
    public async Task WmsGetFeatureInfo_AnEmptyValue_IsRefused(string key)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, Query(GetFeatureInfo130, (key, ""))));

        ShouldBeAnEmptyValue(ex, key);
    }

    // A size, a format and a CRS that the request does not name keep their defaults: 256 x 256 PNG in EPSG:4326
    [Test]
    public async Task WmsGetMap_WithoutSizeFormatOrCrs_IsDrawnWithTheDefaults()
    {
        var world = new OgcContractWorld();
        var query = Query(GetMap130.Where(p => p.Item1 is not ("WIDTH" or "HEIGHT" or "FORMAT" or "CRS")));

        var image = (await Wms(world, query)).ShouldBeOfType<FileContentResult>();

        image.ContentType.ShouldBe("image/png");
        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
        call.Arguments[3].ShouldBe(256);
        call.Arguments[4].ShouldBe(256);
    }

    // ---- WMTS ----

    private static readonly (string, string)[] GetTile =
    [
        ("SERVICE", "WMTS"), ("REQUEST", "GetTile"), ("VERSION", "1.0.0"), ("LAYER", Layer), ("STYLE", "default"),
        ("FORMAT", "image/png"), ("TILEMATRIXSET", "GoogleMapsCompatible"), ("TILEMATRIX", "3"), ("TILEROW", "2"),
        ("TILECOL", "1")
    ];

    private static async Task<IActionResult> Wmts(OgcContractWorld world, QueryCollection query)
    {
        world.Http.Request.QueryString = new QueryString(QueryString(query));
        var controller = new WmtsController(world.Wmts())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(Org, Ds, CancellationToken.None);
    }

    [TestCase("FORMAT", "format")]
    [TestCase("STYLE", "style")]
    [TestCase("TILEMATRIX", "tileMatrix")]
    [TestCase("TILEROW", "tileRow")]
    public async Task WmtsGetTile_AnEmptyValue_IsRefused(string key, string locator)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wmts(world, Query(GetTile, (key, ""))));

        ShouldBeAnEmptyValue(ex, locator);
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task WmtsGetTile_WithoutAFormat_IsStillAMissingParameter()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            Wmts(world, Query(GetTile.Where(p => p.Item1 != "FORMAT"))));

        ex.Code.ShouldBe("MissingParameterValue");
        ex.Locator.ShouldBe("format");
    }

    [Test]
    public async Task WmtsGetCapabilities_AnEmptySections_IsRefused()
    {
        var world = new OgcContractWorld();
        var query = Query([("SERVICE", "WMTS"), ("REQUEST", "GetCapabilities"), ("SECTIONS", "")]);

        ShouldBeAnEmptyValue(await Should.ThrowAsync<OgcException>(() => Wmts(world, query)), "sections");
    }

    // ---- WCS ----

    private static readonly (string, string)[] Wcs10 =
    [
        ("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10.5,40.25,10.75,40.75"),
        ("WIDTH", "100"), ("HEIGHT", "100")
    ];

    private static readonly (string, string)[] Wcs20 =
    [
        ("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SUBSET", "Long(10.5,10.6)"), ("SUBSET", "Lat(40.5,40.6)")
    ];

    private static readonly (string, string)[] Wcs11 =
    [
        ("Identifier", Layer), ("FORMAT", "image/tiff"),
        ("BoundingBox", "40.25,10.5,40.75,10.75,urn:ogc:def:crs:EPSG::4326")
    ];

    [TestCase("1.0.0", "WIDTH")]
    [TestCase("1.0.0", "HEIGHT")]
    [TestCase("1.0.0", "FORMAT")]
    [TestCase("1.0.0", "CRS")]
    [TestCase("1.0.0", "BBOX")]
    [TestCase("1.0.0", "RESPONSE_CRS")]
    [TestCase("1.0.0", "BANDS")]
    [TestCase("1.1.1", "GridBaseCRS")]
    [TestCase("1.1.1", "RangeSubset")]
    [TestCase("2.0.1", "FORMAT", "format")]
    [TestCase("2.0.1", "MEDIATYPE", "mediaType")]
    [TestCase("2.0.1", "OUTPUTCRS")]
    [TestCase("2.0.1", "SCALESIZE")]
    [TestCase("2.0.1", "RANGESUBSET")]
    public async Task WcsGetCoverage_AnEmptyValue_IsRefused_NotServedWithTheDefault(string version, string key,
        string? locator = null)
    {
        var world = new OgcContractWorld();
        var pairs = version switch { "1.0.0" => Wcs10, "1.1.1" => Wcs11, _ => Wcs20 };

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(Org, Ds, version, Query(pairs, (key, ""))));

        // The locator of the refusal of a value of the parameter that is not supported
        ShouldBeAnEmptyValue(ex, locator ?? key);
        ShouldHaveDrawnNothing(world);
    }

    // One of the SUBSETs of a WCS 2.0 request without a value: the subset of the other axis would be served alone
    [Test]
    public async Task Wcs20_AnEmptySubsetBesideAnother_IsRefused()
    {
        var world = new OgcContractWorld();
        var query = Query(Wcs20.Where(p => p.Item1 != "SUBSET").Append(("SUBSET", "Long(10.5,10.6)")).Append(("SUBSET", "")));

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync(Org, Ds, "2.0.1", query));

        ShouldBeAnEmptyValue(ex, "SUBSET");
        ShouldHaveDrawnNothing(world);
    }

    [TestCase("WIDTH", "-5")]
    [TestCase("WIDTH", "0")]
    [TestCase("HEIGHT", "0")]
    public async Task Wcs10_ASizeBelowOnePixel_IsRefused_NotServedAtTheSizeOfTheCoverage(string key, string value)
    {
        // WIDTH=0 was served at the native width, while -5 was refused
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query(Wcs10, (key, value))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe(key);
        ex.Message.ShouldBe($"Parameter '{key}' must be at least 1");
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task Wcs20_WithoutAFormat_IsTheNativeTiff()
    {
        var world = new OgcContractWorld();

        var result = await world.Wcs().GetCoverageAsync(Org, Ds, "2.0.1",
            Query(Wcs20.Where(p => p.Item1 != "FORMAT")));

        result.ContentType.ShouldBe("image/tiff");
    }

    // ---- OGC API Features ----

    [Test]
    public async Task OgcApiItems_AnEmptyBbox_IsRefused()
    {
        var world = new OgcContractWorld();
        world.Http.Request.QueryString = new QueryString("?bbox=");
        var controller = new OgcApiController(
            new OgcApiFeaturesManager(world.Dependencies, NullLogger<OgcApiFeaturesManager>.Instance), null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };

        // The binding of the action reads the empty bbox as none
        var ex = await Should.ThrowAsync<OgcException>(() =>
            controller.Items(Org, Ds, "vector.geojson", bbox: null, ct: CancellationToken.None));

        ShouldBeAnEmptyValue(ex, "bbox");
    }
}
