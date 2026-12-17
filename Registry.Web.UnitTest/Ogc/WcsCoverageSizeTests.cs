using System.Globalization;
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers.Wcs;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// WCS GetCoverage returns the coverage at its native size, or the size asked for, in WCS 1.0, 1.1 and 2.0:
/// <see cref="WcsCoverageService"/> owns the native grid and the limit, a budget of pixels (width x height) and a
/// largest side, and above the limit the answer is an exception that states it, never a smaller image.
/// </summary>
[TestFixture]
public class WcsCoverageSizeTests
{
    private const string Layer = OgcContractWorld.Layer;

    // The coverage is [10, 40, 11, 41] over 6272 x 5120 pixels: a pixel is 1/6272 degree wide and 1/5120 high
    private const double Dx = 1.0 / OgcContractWorld.NativeWidth;
    private const double Dy = 1.0 / OgcContractWorld.NativeHeight;

    private static QueryCollection Query(params (string Key, string Value)[] pairs) =>
        new QueryCollection(pairs.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new StringValues(g.Select(p => p.Value).ToArray()), StringComparer.OrdinalIgnoreCase));

    private static string Lon(int pixels) => FormattableString.Invariant($"{10 + pixels * Dx:R}");

    private static string Lat(int pixels) => FormattableString.Invariant($"{41 - pixels * Dy:R}");

    // A request for the part of the coverage that is the top-left <width> x <height> pixels
    private static QueryCollection Version20(int width, int height, params (string Key, string Value)[] more) =>
        Query([("COVERAGEID", Layer), ("FORMAT", "image/tiff"),
            ("SUBSET", $"Long(10,{Lon(width)})"), .. more, ("SUBSET", $"Lat({Lat(height)},41)")]);

    private static (int Width, int Height) RenderedSize(OgcContractWorld world)
    {
        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == "RenderRasterRegion");
        return (call.Arguments[3].ShouldBeOfType<int>(), call.Arguments[4].ShouldBeOfType<int>());
    }

    // ---- GetCoverage without a subset: the grid DescribeCoverage gives (or the exception above the limit) ----

    [Test]
    public async Task Wcs20_WithoutASubset_AtTheNativeSizeWithinTheLimit_ReturnsTheGridOfDescribeCoverage()
    {
        var world = new OgcContractWorld();

        var described = XDocument.Parse(await world.Wcs().DescribeCoverageAsync("org", "ds", "2.0.1", Layer));
        var high = described.Descendants().Single(e => e.Name.LocalName == "high").Value;
        high.ShouldBe($"{OgcContractWorld.NativeWidth - 1} {OgcContractWorld.NativeHeight - 1}");

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff")));

        RenderedSize(world).ShouldBe((OgcContractWorld.NativeWidth, OgcContractWorld.NativeHeight));
    }

    [TestCase("2.0.1")]
    [TestCase("1.1.1")]
    [TestCase("1.0.0")]
    public async Task WithoutASubset_AboveTheLimit_IsAnExceptionThatStatesTheLimit(string version)
    {
        var world = new OgcContractWorld();
        var query = version switch
        {
            "2.0.1" => Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff")),
            "1.1.1" => Query(("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", "40,10,41,11,urn:ogc:def:crs:EPSG::4326")),
            _ => Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10,40,11,41"))
        };

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs(maxPixels: 4096).GetCoverageAsync("org", "ds", version, query));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        // 6272 x 5120 is 32,112,640 pixels, 4096 x 4096 is 16,777,216
        ex.Message.ShouldContain($"{OgcContractWorld.NativeWidth} x {OgcContractWorld.NativeHeight} pixels (32,112,640)");
        ex.Message.ShouldContain("limit of 16,777,216 pixels (4096 x 4096) per request");
        world.Wrapper.Verify(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>()), Times.Never);
    }

    [TestCase("1.1.1")]
    [TestCase("1.0.0")]
    public async Task WithoutASubset_AtTheNativeSizeWithinTheLimit_ReturnsTheNativeGrid(string version)
    {
        var world = new OgcContractWorld();
        var query = version == "1.1.1"
            ? Query(("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", "40,10,41,11,urn:ogc:def:crs:EPSG::4326"))
            : Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10,40,11,41"));

        await world.Wcs().GetCoverageAsync("org", "ds", version, query);

        RenderedSize(world).ShouldBe((OgcContractWorld.NativeWidth, OgcContractWorld.NativeHeight));
    }

    // ---- A subset of 256 x 256 pixels returns 256 x 256 ----

    [Test]
    public async Task Wcs20_ASubsetOf256x256Pixels_Returns256x256()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1", Version20(256, 256));

        RenderedSize(world).ShouldBe((256, 256));
    }

    [Test]
    public async Task Wcs11_ASubsetOf256x256Pixels_Returns256x256()
    {
        var world = new OgcContractWorld();
        // urn:ogc:def:crs:EPSG::4326 writes latitude first
        var bbox = FormattableString.Invariant($"{Lat(256)},10,41,{Lon(256)},urn:ogc:def:crs:EPSG::4326");

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1",
            Query(("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", bbox)));

        RenderedSize(world).ShouldBe((256, 256));
    }

    // The client of WCS 1.1 that sends a grid (GDAL's) gives the box of the grid points, the centres of the outer pixels
    // (OGC 07-067r5): the region is that box and half a pixel more on every side, which is the pixels of the grid
    [Test]
    public async Task Wcs11_AGridOfGridPoints_IsTheRegionOfItsPixels_AndItsSize()
    {
        var world = new OgcContractWorld();
        // The centres of the first and the last of 256 pixels, west to east and top to bottom
        var box = FormattableString.Invariant(
            $"{10 + Dx / 2:R},{41 - (255 + 0.5) * Dy:R},{10 + (255 + 0.5) * Dx:R},{41 - Dy / 2:R},urn:ogc:def:crs:OGC:1.3:CRS84");

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", box),
            ("GridOffsets", FormattableString.Invariant($"{Dx:R},0,0,{-Dy:R}"))));

        RenderedSize(world).ShouldBe((256, 256));
        var rendered = world.Wrapper.Invocations.Single(i => i.Method.Name == "RenderRasterRegion").Arguments[1]
            .ShouldBeOfType<double[]>();
        rendered[0].ShouldBe(10, 1e-12);
        rendered[2].ShouldBe(10 + 256 * Dx, 1e-12);
        rendered[1].ShouldBe(41 - 256 * Dy, 1e-12);
        rendered[3].ShouldBe(41, 1e-12);
    }

    [Test]
    public async Task Wcs11_DescribeCoverage_GivesTheGridPointsOfTheCoverage_InLongitudeLatitudeOrder()
    {
        var world = new OgcContractWorld();

        var described = XDocument.Parse(await world.Wcs().DescribeCoverageAsync("org", "ds", "1.1.1", Layer));

        string Value(string name) => described.Descendants().Single(e => e.Name.LocalName == name).Value;
        double[] Pair(string text) => [.. text.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture))];
        // The grid is in CRS84, longitude first, and the first box is in it (GDAL takes the size from that one)
        Value("GridBaseCRS").ShouldBe("urn:ogc:def:crs:OGC:1.3:CRS84");
        var first = described.Descendants().First(e => e.Name.LocalName == "BoundingBox");
        first.Attribute("crs")!.Value.ShouldBe("urn:ogc:def:crs:OGC:1.3:CRS84");
        // The origin is the centre of the first pixel, and the box spans the centres of the outer ones: a client takes
        // the size of the grid as the span over the offset, plus one
        var origin = Pair(Value("GridOrigin"));
        origin[0].ShouldBe(10 + Dx / 2, 1e-12);
        origin[1].ShouldBe(41 - Dy / 2, 1e-12);
        var low = Pair(first.Elements().Single(e => e.Name.LocalName == "LowerCorner").Value);
        var high = Pair(first.Elements().Single(e => e.Name.LocalName == "UpperCorner").Value);
        ((high[0] - low[0]) / Dx + 1).ShouldBe(OgcContractWorld.NativeWidth, 1e-6);
        ((high[1] - low[1]) / Dy + 1).ShouldBe(OgcContractWorld.NativeHeight, 1e-6);
    }

    [Test]
    public async Task Wcs10_ASubsetOf256x256Pixels_Returns256x256()
    {
        var world = new OgcContractWorld();
        var bbox = FormattableString.Invariant($"10,{Lat(256)},{Lon(256)},41");

        await world.Wcs().GetCoverageAsync("org", "ds", "1.0.0",
            Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", bbox)));

        RenderedSize(world).ShouldBe((256, 256));
    }

    // ---- The size asked for is honoured, and the limit is an exception ----

    [Test]
    public async Task Wcs20_ScaleSize_IsTheOutputSize()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(4000),Lat(3000)")));

        RenderedSize(world).ShouldBe((4000, 3000));
    }

    [Test]
    public async Task Wcs20_ScaleSize_OfTheSizeTheSubsetHas_Returns256x256()
    {
        // What gdal_translate -srcwin 0 0 256 256 sends: the subset and the size of it
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1", Version20(256, 256, ("SCALESIZE", "Long(256),Lat(256)")));

        RenderedSize(world).ShouldBe((256, 256));
    }

    [Test]
    public async Task Wcs20_ScaleFactor_ScalesTheNativeSizeOfTheSubset()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1", Version20(1000, 800, ("SCALEFACTOR", "0.5")));

        RenderedSize(world).ShouldBe((500, 400));
    }

    [Test]
    public async Task Wcs20_ScaleAxes_ScalesEachAxis()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Version20(1000, 800, ("SCALEAXES", "Long(0.5),Lat(0.25)")));

        RenderedSize(world).ShouldBe((500, 200));
    }

    [Test]
    public async Task Wcs20_AskedSizeAboveTheBudget_IsAnExceptionNotASmallerImage()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(9000),Lat(9000)"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("size");
        ex.Message.ShouldBe("The coverage would be 9000 x 9000 pixels (81,000,000), above the WCS limit of 67,108,864 " +
                            "pixels (8192 x 8192) per request. Ask for a subset or a smaller size (SCALESIZE, SCALEFACTOR, " +
                            "WIDTH, HEIGHT).");
        world.Wrapper.Verify(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
            It.IsAny<uint?>()), Times.Never);
    }

    // GDAL reads a coverage in strips of 512 rows of its full width: the strip of a raster wider than 8192 pixels is
    // within the budget, whatever its width, up to the side libddb renders
    [TestCase("2.0.1")]
    [TestCase("1.0.0")]
    public async Task AStripWiderThan8192_IsWithinTheBudget(string version)
    {
        var world = new OgcContractWorld();
        var query = version == "2.0.1"
            ? Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(13568),Lat(512)"))
            : Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10,40,11,41"),
                ("WIDTH", "13568"), ("HEIGHT", "512"));

        await world.Wcs().GetCoverageAsync("org", "ds", version, query);

        RenderedSize(world).ShouldBe((13568, 512));
    }

    [TestCase(32769, 10)]
    [TestCase(10, 32769)]
    public async Task ASideAboveWhatLibddbRenders_IsAnException_WithinTheBudgetOrNot(int width, int height)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "1.0.0",
            Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10,40,11,41"),
                ("WIDTH", width.ToString(CultureInfo.InvariantCulture)),
                ("HEIGHT", height.ToString(CultureInfo.InvariantCulture)))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Message.ShouldBe($"The coverage would be {width} x {height} pixels, above the WCS limit of 32768 pixels a " +
                            "side. Ask for a subset or a smaller size (SCALESIZE, SCALEFACTOR, WIDTH, HEIGHT).");

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(32768),Lat(10)")));
        RenderedSize(world).ShouldBe((32768, 10));
    }

    [Test]
    public async Task Wcs11_GridOffsets_GiveTheSize()
    {
        var world = new OgcContractWorld();

        // The box of a grid is that of its grid points: half a pixel (0.0001) inside the region on every side. The box
        // and the offsets are in the order of EPSG:4326, latitude first
        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1",
            Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
                ("BoundingBox", "40.0001,10.0001,40.9999,10.9999,urn:ogc:def:crs:EPSG::4326"),
                ("GridOffsets", "-0.0002,0.0002")));

        RenderedSize(world).ShouldBe((5000, 5000));
    }

    [Test]
    public async Task ASmallSize_IsNotRaisedToAMinimum()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(10),Lat(8)")));

        RenderedSize(world).ShouldBe((10, 8));
    }

    [Test]
    public async Task TheLimit_IsTheConfiguredOne()
    {
        var world = new OgcContractWorld();

        // A setting of 1000 is a budget of 1000 x 1000 pixels, in any shape
        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs(maxPixels: 1000).GetCoverageAsync("org", "ds",
            "2.0.1", Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(1001),Lat(1000)"))));
        ex.Message.ShouldContain("1001 x 1000 pixels (1,001,000), above the WCS limit of 1,000,000 pixels (1000 x 1000) " +
                                 "per request");

        await world.Wcs(maxPixels: 1000).GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(4000),Lat(250)")));
        RenderedSize(world).ShouldBe((4000, 250));
    }

    // libddb renders at most 32768 pixels a side: a configured side above is used as 32768, and the start says so
    [Test]
    public async Task AConfiguredLimitAboveWhatLibddbRenders_Is32768()
    {
        var world = new OgcContractWorld();
        world.WcsService(maxPixels: 40000).MaxCoverageSizePixels.ShouldBe(32768);
        world.WcsService(maxPixels: 40000).MaxCoveragePixels.ShouldBe(32768L * 32768);

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs(maxPixels: 40000).GetCoverageAsync("org", "ds",
            "2.0.1", Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(32769),Lat(10)"))));
        ex.Message.ShouldContain("limit of 32768 pixels a side");

        var warning = Registry.Web.Hosting.StartupBanner.WcsCoverageSizeWarning(
            new DownloadOptions { MaxWcsCoverageSizePixels = 40000 });
        warning.ShouldNotBeNull();
        warning.ShouldContain("40000");
        warning.ShouldContain("32768");
        Registry.Web.Hosting.StartupBanner.WcsCoverageSizeWarning(new DownloadOptions { MaxWcsCoverageSizePixels = 10000 })
            .ShouldBeNull();
        Registry.Web.Hosting.StartupBanner.WcsCoverageSizeWarning(new DownloadOptions()).ShouldBeNull();
        new DownloadOptions { MaxWcsCoverageSizePixels = 40000 }.WcsCoverageSizeInForce().ShouldBe(32768);
        new DownloadOptions { MaxWcsCoverageSizePixels = 10000 }.WcsCoveragePixelBudget().ShouldBe(100_000_000);
        new DownloadOptions { MaxWcsCoverageSizePixels = 5000 }.WcsCoverageSizeInForce().ShouldBe(5000);
    }

    // libddb refuses a render whose warp would be more than 2 GiB of raster data (many bands, Float32): the WCS client
    // gets that refusal as an OGC exception, 400, in the words of this service with the numbers of libddb (not the name
    // of its function), and nothing is logged as an error or a warning
    [Test]
    public async Task TheRefusalOfLibddbOfMoreThan2GiB_IsAnOgcException400InTheWordsOfTheService_NotAnError()
    {
        const string refusal = "renderRasterRegion: the region would need 2.75 GiB of raster data (8192 x 8192 pixels, " +
                               "11 bands of 4 bytes), more than the 2.00 GiB limit: ask a smaller size or fewer bands";
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
                It.IsAny<uint?>()))
            .Throws(new Registry.Ports.DroneDB.DdbInvalidArgumentsException(refusal));

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
                Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(8192),Lat(8192)"))));
        ex.Message.ShouldBe("The coverage would need 2.75 GiB of raster data (8192 x 8192 pixels, 11 bands of 4 bytes), " +
                            "above the 2 GiB limit of one request. Ask for a subset or a smaller size (SCALESIZE, " +
                            "SCALEFACTOR, WIDTH, HEIGHT).");

        var log = new Registry.Web.Test.Support.RecordingLogger<OgcExceptionFilter>();
        var http = new DefaultHttpContext();
        http.Request.Path = "/orgs/org/ds/ds/wcs";
        http.Request.QueryString = new QueryString("?SERVICE=WCS&VERSION=2.0.1&REQUEST=GetCoverage");
        var context = new Microsoft.AspNetCore.Mvc.Filters.ExceptionContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()), [])
        {
            Exception = ex
        };

        new OgcExceptionFilter(log).OnException(context);

        var result = context.Result.ShouldBeOfType<Microsoft.AspNetCore.Mvc.ContentResult>();
        result.StatusCode.ShouldBe(400);
        result.Content.ShouldNotBeNull().ShouldContain("InvalidParameterValue");
        result.Content.ShouldContain("above the 2 GiB limit of one request");
        result.Content.ShouldNotContain("renderRasterRegion");
        log.Entries.ShouldNotContain(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [TestCase("renderRasterRegion: the region would need 2.25 GiB of raster data (8192 x 8192 pixels, 9 bands of 4 bytes), " +
              "more than the 2.00 GiB limit: ask a smaller size or fewer bands",
        "The coverage would need 2.25 GiB of raster data (8192 x 8192 pixels, 9 bands of 4 bytes), above the 2 GiB limit " +
        "of one request. Ask for a subset or a smaller size (SCALESIZE, SCALEFACTOR, WIDTH, HEIGHT).", "size")]
    [TestCase("renderRasterRegion: the region would need 2.50 GiB of raster data (1 x 1 pixels, 1 band of 1 byte), " +
              "more than the 2.10 GiB limit: ask a smaller size or fewer bands",
        "The coverage would need 2.5 GiB of raster data (1 x 1 pixels, 1 band of 1 byte), above the 2.1 GiB limit " +
        "of one request. Ask for a subset or a smaller size (SCALESIZE, SCALEFACTOR, WIDTH, HEIGHT).", "size")]
    [TestCase("renderRasterRegion: band 5 out of range [1,4]", "Band 5 out of range [1,4]", null)]
    public void ARefusalOfLibddb_ReachesTheClientWithoutTheNameOfItsFunction(string refusal, string message, string? locator)
    {
        var ex = WcsRenderRefusal.ToOgcException(new Registry.Ports.DroneDB.DdbInvalidArgumentsException(refusal));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Message.ShouldBe(message);
        ex.Locator.ShouldBe(locator);
    }

    [Test]
    public void TheLimit_DefaultsTo8192Squared()
    {
        DownloadOptions.DefaultMaxWcsCoverageSizePixels.ShouldBe(8192);
        new OgcContractWorld().WcsService().MaxCoveragePixels.ShouldBe(8192L * 8192);
        new OgcContractWorld().WcsService().MaxCoverageSizePixels.ShouldBe(8192);
        new OgcContractWorld().WcsService(maxPixels: 0).MaxCoverageSizePixels.ShouldBe(8192);
    }

    // ---- DescribeCoverage of the three versions says what GetCoverage serves ----

    [Test]
    public async Task DescribeCoverage_OfEveryVersion_HasTheSameNativeGrid()
    {
        var world = new OgcContractWorld();
        var wcs = world.Wcs();
        var grid = WcsCoverageService.NativeGrid(
            new WcsRasterInfo(OgcContractWorld.NativeWidth, OgcContractWorld.NativeHeight, 3, []), [10, 40, 11, 41]);
        grid.Width.ShouldBe(OgcContractWorld.NativeWidth);
        grid.Dx.ShouldBe(Dx, 1e-15);

        var v20 = XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "2.0.1", Layer));
        var v11 = XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "1.1.1", Layer));
        var v10 = XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "1.0.0", Layer));

        var expected = $"{OgcContractWorld.NativeWidth - 1} {OgcContractWorld.NativeHeight - 1}";
        v20.Descendants().Single(e => e.Name.LocalName == "high").Value.ShouldBe(expected);
        v10.Descendants().Single(e => e.Name.LocalName == "high").Value.ShouldBe(expected);

        double Pixel(XDocument d, int i) => double.Parse(
            d.Descendants().Where(e => e.Name.LocalName == "GridOffsets").Single().Value.Split(' ')[i],
            System.Globalization.CultureInfo.InvariantCulture);
        // 2dGridIn2dCrs: the offset vector of each grid axis, two coordinates each
        var offsets = v11.Descendants().Single(e => e.Name.LocalName == "GridOffsets").Value.Split(' ');
        offsets.Length.ShouldBe(4);
        Pixel(v11, 0).ShouldBe(Dx, 1e-15);
        Pixel(v11, 1).ShouldBe(0);
        Pixel(v11, 2).ShouldBe(0);
        Pixel(v11, 3).ShouldBe(-Dy, 1e-15);
        double.Parse(v20.Descendants().First(e => e.Name.LocalName == "offsetVector").Value.Split(' ')[0],
            System.Globalization.CultureInfo.InvariantCulture).ShouldBe(Dx, 1e-15);
    }

    [Test]
    public void NativeGrid_OfARasterWhoseSizeCouldNotBeRead_IsASquareOf1024()
    {
        var grid = WcsCoverageService.NativeGrid(WcsRasterInfo.Empty, [0, 0, 2, 1]);

        (grid.Width, grid.Height).ShouldBe((1024, 1024));
        grid.Dx.ShouldBe(2.0 / 1024);
        grid.Dy.ShouldBe(1.0 / 1024);
    }

    [Test]
    public void SizeOf_IsTheSpanOverThePixelSize_AtLeastOnePixel()
    {
        var grid = new WcsGrid(1000, 500, 0.001, 0.002);

        grid.SizeOf([0, 0, 0.256, 0.5]).ShouldBe((256, 250));
        grid.SizeOf([0, 0, 0.0001, 0.0001]).ShouldBe((1, 1));
    }

    // ---- The Scaling extension parser ----

    [TestCase(null, null, null, null, null)]
    [TestCase("2", null, null, 2000, 2000)]
    [TestCase("0.1", null, null, 100, 100)]
    [TestCase(null, "x(0.5),y(2)", null, 500, 2000)]
    [TestCase(null, "Lat(2)", null, 1000, 2000)]
    [TestCase(null, null, "i(10),j(20)", 10, 20)]
    [TestCase(null, null, "Long(300)", 300, 1000)]
    public void ScalingParser_GivesTheSizeOfTheOutput(string? factor, string? axes, string? size, int? width, int? height)
    {
        var parsed = WcsScalingParser.Parse(factor, axes, size, (1000, 1000));

        if (width is null) parsed.ShouldBeNull();
        else parsed.ShouldBe((width.Value, height!.Value));
    }

    // OGC 12-039 Table 7: InvalidScaleFactor (a factor that is not a positive number) and ScaleAxisUndefined (an
    // axis the coverage does not have), both HTTP 404; the standard has no code for the other errors
    [TestCase("0", null, null, "InvalidScaleFactor", 404)]
    [TestCase("-1", null, null, "InvalidScaleFactor", 404)]
    [TestCase("abc", null, null, "InvalidScaleFactor", 404)]
    [TestCase(null, "x(0)", null, "InvalidScaleFactor", 404)]
    [TestCase(null, "x(abc)", null, "InvalidScaleFactor", 404)]
    [TestCase(null, null, "z(10)", "ScaleAxisUndefined", 404)]
    [TestCase(null, "z(2)", null, "ScaleAxisUndefined", 404)]
    [TestCase(null, null, "x(0)", "InvalidParameterValue", 400)]
    [TestCase(null, null, "x(1.5)", "InvalidParameterValue", 400)]
    [TestCase(null, null, "x", "InvalidParameterValue", 400)]
    [TestCase(null, null, "x(1),x(2)", "InvalidParameterValue", 400)]
    [TestCase("2", "x(2)", null, "InvalidParameterValue", 400)]
    public void ScalingParser_RefusesWhatItCannotRead(string? factor, string? axes, string? size, string code, int http)
    {
        var ex = Should.Throw<OgcException>(() => WcsScalingParser.Parse(factor, axes, size, (1000, 1000)));

        ex.Code.ShouldBe(code);
        ex.HttpStatusCode.ShouldBe(http);
    }

    [Test]
    public async Task Wcs20_GetCapabilities_AdvertisesTheScalingConformanceClass()
    {
        // OGC 12-039 requirement 1 (extension-identifier): the URI is a Profile of the ServiceIdentification
        var world = new OgcContractWorld();

        var xml = await world.Wcs().GetCapabilitiesAsync("org", "ds", "2.0.1");

        var identification = System.Xml.Linq.XDocument.Parse(xml).Descendants()
            .Single(e => e.Name.LocalName == "ServiceIdentification");
        identification.Elements().Where(e => e.Name.LocalName == "Profile").Select(e => e.Value).ShouldBe(
        [
            "http://www.opengis.net/spec/WCS/2.0/conf/core",
            "http://www.opengis.net/spec/WCS_protocol-binding_get-kvp/1.0/conf/get-kvp",
            "http://www.opengis.net/spec/WCS_service-extension_scaling/1.0/conf/scaling"
        ]);
    }

    [Test]
    public async Task Wcs20_GetCoverage_WithAScaleFactorThatIsNotPositive_IsInvalidScaleFactor()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALEFACTOR", "0"))));

        ex.Code.ShouldBe("InvalidScaleFactor");
        ex.HttpStatusCode.ShouldBe(404);
    }
}
