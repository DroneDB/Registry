using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// Every CRS the WMS lists renders: <c>CRS:84</c> (and its other spellings) is WGS 84 longitude first, rendered by
/// libddb as EPSG:4326, so a GetMap in it draws what the same area in EPSG:4326 draws. It reached libddb as written,
/// which PROJ does not read: the layer was drawn transparent with a 200, two warnings and an error of the render cache. A
/// CRS the server does not render is InvalidCRS (400) before any render. A layer that fails to render for what the
/// request asked is no warning and no error of the render cache; a failure of the server stays one.
/// </summary>
[TestFixture]
public class WmsCrsTests
{
    private const string Layer = OgcContractWorld.Layer;

    private static async Task<IActionResult> Wms(OgcContractWorld world, string query, WmsManager? manager = null)
    {
        world.Http.Request.QueryString = new QueryString(query);
        var controller = new WmsController(manager ?? world.Wms())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(OgcContractWorld.Org, OgcContractWorld.Ds, CancellationToken.None);
    }

    private static string GetMap(string version, string crs, string bbox) =>
        $"?SERVICE=WMS&REQUEST=GetMap&VERSION={version}&LAYERS={Layer}&STYLES=&FORMAT=image/png&TRANSPARENT=TRUE" +
        $"&WIDTH=800&HEIGHT=700&{(version == "1.3.0" ? "CRS" : "SRS")}={Uri.EscapeDataString(crs)}&BBOX={bbox}";

    private static (double[] Bbox, string Crs) Rendered(OgcContractWorld world)
    {
        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
        return (call.Arguments[1].ShouldBeOfType<double[]>(), call.Arguments[2].ShouldBeOfType<string>());
    }

    [TestCase("1.3.0", "CRS:84")]
    [TestCase("1.3.0", "OGC:CRS84")]
    [TestCase("1.3.0", "http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [TestCase("1.3.0", "urn:ogc:def:crs:OGC:1.3:CRS84")]
    [TestCase("1.1.1", "CRS:84")]
    public async Task AGetMapInCrs84_RendersWhatTheSameAreaInEpsg4326Renders(string version, string crs)
    {
        // The same window: longitude first in CRS84, latitude first in EPSG:4326 of WMS 1.3.0
        var crs84 = new OgcContractWorld();
        var epsg4326 = new OgcContractWorld();

        var image = await Wms(crs84, GetMap(version, crs, "10.4,40.3,10.6,40.45"));
        await Wms(epsg4326, GetMap("1.3.0", "EPSG:4326", "40.3,10.4,40.45,10.6"));

        image.ShouldBeOfType<FileContentResult>().FileContents.ShouldBe(OgcContractWorld.Tiff);
        var (box, code) = Rendered(crs84);
        code.ShouldBe("EPSG:4326");
        box.ShouldBe(Rendered(epsg4326).Bbox);
        // Longitude first, the window snapped to the pixel grid of the request (at most half a pixel)
        const double halfPixelX = 0.2 / 800 / 2, halfPixelY = 0.15 / 700 / 2;
        box[0].ShouldBe(10.4, halfPixelX);
        box[1].ShouldBe(40.3, halfPixelY);
        box[2].ShouldBe(10.6, halfPixelX);
        box[3].ShouldBe(40.45, halfPixelY);
    }

    [Test]
    public async Task AGetFeatureInfoInCrs84_QueriesTheRasterInEpsg4326()
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.QueryRasterPoint(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(),
            It.IsAny<string?>())).Returns("{}");

        await Wms(world, $"?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&QUERY_LAYERS={Layer}&LAYERS={Layer}" +
                         "&CRS=CRS:84&BBOX=10,40,11,41&WIDTH=100&HEIGHT=100&I=50&J=50&INFO_FORMAT=application/json");

        // The centre of the pixel (50, 50) of the box, longitude first
        world.Wrapper.Verify(w => w.QueryRasterPoint(It.IsAny<string>(), It.Is<double>(x => Math.Abs(x - 10.505) < 1e-9),
            It.Is<double>(y => Math.Abs(y - 40.495) < 1e-9), "EPSG:4326"), Times.Once);
    }

    [TestCase("EPSG:32632")]
    [TestCase("CRS:83")]
    public async Task ACrsTheServerDoesNotRender_IsInvalidCrs400_BeforeAnyRender(string crs)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, GetMap("1.3.0", crs, "10.4,40.3,10.6,40.45")));

        ex.Code.ShouldBe("InvalidCRS");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Message.ShouldBe($"CRS '{crs}' is not supported; use one of EPSG:4326, EPSG:3857, CRS:84");
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name.StartsWith("Render", StringComparison.Ordinal));
    }

    [Test]
    public async Task GetCapabilities_ListsTheCrsGetMapRenders()
    {
        var world = new OgcContractWorld();

        var caps = await world.Wms().GetCapabilitiesAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.3.0");

        var listed = System.Xml.Linq.XDocument.Parse(caps).Descendants().Where(e => e.Name.LocalName == "CRS")
            .Select(e => e.Value).ToList();
        listed.ShouldBe(["EPSG:4326", "EPSG:3857", "CRS:84"]);
        foreach (var crs in listed)
            Should.NotThrow(() => Registry.Web.Utilities.Ogc.WmsValidator.ResolveCrs(crs));
    }

    // libddb refuses what the request asked (an area or a size it does not render): the layer is left out of the image,
    // which the client gets, with one Debug line of the manager and of the render cache, no warning, no error
    [Test]
    public async Task ALayerRefusedForTheRequest_IsNoWarningAndNoErrorOfTheRenderCache()
    {
        var world = new OgcContractWorld();
        var refusal = new DdbInvalidArgumentsException("Invalid extent");
        FailRenders(world, refusal);
        var logger = new CapturingLogger<WmsManager>();
        var cacheLogger = new CapturingLogger<CacheManager>();

        var image = await Wms(world, GetMap("1.3.0", "EPSG:3857", "1113194,4865942,1224514,4974000"),
            world.Wms(logger, cacheLogger));

        image.ShouldBeOfType<FileContentResult>().FileContents.ShouldNotBeEmpty();
        logger.Records.ShouldNotContain(r => r.Level >= LogLevel.Warning);
        logger.Records.ShouldContain(r => r.Level == LogLevel.Debug && r.Message.Contains("Invalid extent"));
        cacheLogger.Records.ShouldNotContain(r => r.Level >= LogLevel.Warning);
        cacheLogger.Records.ShouldNotContain(r => r.Message.StartsWith("Failed to generate data", StringComparison.Ordinal));
    }

    [Test]
    public async Task ALayerThatFailsOnTheServer_StaysAWarningAndAnErrorOfTheRenderCache()
    {
        var world = new OgcContractWorld();
        var fault = new IOException("read error");
        FailRenders(world, fault);
        var logger = new CapturingLogger<WmsManager>();
        var cacheLogger = new CapturingLogger<CacheManager>();

        var image = await Wms(world, GetMap("1.3.0", "EPSG:3857", "1113194,4865942,1224514,4974000"),
            world.Wms(logger, cacheLogger));

        image.ShouldBeOfType<FileContentResult>().FileContents.ShouldNotBeEmpty();
        logger.Records.ShouldContain(r => r.Level == LogLevel.Warning && r.Exception == fault);
        cacheLogger.Records.ShouldContain(r => r.Level == LogLevel.Error && r.Exception != null &&
                                               r.Exception.InnerException == fault &&
                                               r.Message.StartsWith("Failed to generate data", StringComparison.Ordinal));
    }

    // The lines of a failed layer give the bbox as a client writes it, whatever the culture of the server
    [Test]
    [SetCulture("it-IT")]
    public async Task TheBboxOfALayerFailure_IsWrittenWithDecimalPoints()
    {
        var world = new OgcContractWorld();
        FailRenders(world, new IOException("read error"));
        var logger = new CapturingLogger<WmsManager>();

        await Wms(world, GetMap("1.3.0", "EPSG:4326", "40.25,10.5,40.75,10.75"), world.Wms(logger));

        // Four numbers, longitude first, each with a '.' (in it-IT a number is "10,5": eight parts, no point)
        var line = logger.Records.First(r => r.Level == LogLevel.Warning).Message;
        line.ShouldMatch(@"bbox=\[10\.5\d*,40\.25\d*,10\.75\d*,40\.75\d*\]");
    }

    private static void FailRenders(OgcContractWorld world, Exception failure)
    {
        world.Wrapper.Setup(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
            It.IsAny<uint?>())).Throws(failure);
        world.Wrapper.Setup(w => w.RenderRasterRegionPixels(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<RasterPixelsReader>())).Throws(failure);
    }
}
