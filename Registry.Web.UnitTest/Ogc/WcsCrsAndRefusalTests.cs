using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// The CRS of the output of a WCS render reaches libddb as a code PROJ reads: <c>CRS:84</c> in RESPONSE_CRS was passed as
/// written and refused with PROJ's own message; a CRS the server cannot render is an exception that lists those it does.
/// The refusals state their numbers as a client parses them whatever the culture of the server (an extent read
/// "[-91,99, -91,98]" in it-IT), and a size one pixel above the budget does not read as the budget. A WCS 1.1
/// BoundingBox wholly outside the coverage is refused for its place, not for the size of the area far away.
/// </summary>
[TestFixture]
public class WcsCrsAndRefusalTests
{
    private const string Layer = OgcContractWorld.Layer;

    // A window inside the coverage [10, 40, 11, 41], longitude first
    private static readonly double[] Window = [10.5, 40.25, 10.75, 40.75];

    private static QueryCollection Query(params (string Key, string Value)[] pairs) =>
        new(pairs.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new StringValues(g.Select(p => p.Value).ToArray()),
                StringComparer.OrdinalIgnoreCase));

    private static string? RenderedOutputCrs(OgcContractWorld world) =>
        (string?)world.Wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion))
            .Arguments[7];

    private static QueryCollection Wcs10(params (string Key, string Value)[] more) =>
        Query([("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10.5,40.25,10.75,40.75"),
            ("WIDTH", "100"), ("HEIGHT", "100"), .. more]);

    // ---- The CRS of the output ----

    [TestCase("CRS:84", "EPSG:4326")]
    [TestCase("OGC:CRS84", "EPSG:4326")]
    [TestCase("EPSG:3857", "EPSG:3857")]
    [TestCase("EPSG:32632", "EPSG:32632")]
    [TestCase("urn:ogc:def:crs:EPSG::32632", "EPSG:32632")]
    public async Task Wcs10_ResponseCrs_ReachesLibddbAsACodeItReads(string responseCrs, string code)
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Wcs10(("RESPONSE_CRS", responseCrs)));

        RenderedOutputCrs(world).ShouldBe(code);
    }

    [Test]
    public async Task Wcs10_ACrsInCrs84Spelling_IsTheBoxCrs()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"),
            ("CRS", "OGC:CRS84"), ("BBOX", "10.5,40.25,10.75,40.75"), ("WIDTH", "100"), ("HEIGHT", "100")));

        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
        call.Arguments[2].ShouldBe("EPSG:4326");
        call.Arguments[1].ShouldBe(Window);
    }

    [Test]
    public async Task Wcs10_ABoxCrsTheServerDoesNotRender_IsRefusedWithTheList()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "1.0.0",
            Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:32632"), ("BBOX", "1,2,3,4"),
                ("WIDTH", "10"), ("HEIGHT", "10"))));

        ex.HttpStatusCode.ShouldBe(400);
        ex.Message.ShouldBe("CRS 'EPSG:32632' is not supported; use one of EPSG:4326, EPSG:3857, CRS:84");
    }

    [Test]
    public async Task Wcs20_OutputCrsInCrs84_IsWgs84()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1", Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"),
            ("SUBSET", "Long(10.5,10.6)"), ("SUBSET", "Lat(40.5,40.6)"),
            ("OUTPUTCRS", "http://www.opengis.net/def/crs/OGC/1.3/CRS84")));

        RenderedOutputCrs(world).ShouldBe("EPSG:4326");
    }

    [Test]
    public async Task Wcs10_AResponseCrsThatNamesNoCrs_IsRefusedWithTheList_BeforeAnyRender()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Wcs10(("RESPONSE_CRS", "CRS:83"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("RESPONSE_CRS");
        ex.Message.ShouldBe("The CRS 'CRS:83' of RESPONSE_CRS is not supported; use one of EPSG:4326, EPSG:3857, CRS:84 " +
                            "or another EPSG code");
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
    }

    // An EPSG code PROJ does not know is refused by libddb ("Invalid output CRS: EPSG:999999", its words): the client
    // reads the refusal of its parameter with the list, as for any other CRS the server does not render
    private static OgcContractWorld WorldThatRefusesTheOutputCrs(string code)
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), code, It.IsAny<uint?>()))
            .Throws(new DdbInvalidArgumentsException("Invalid output CRS: " + code));
        return world;
    }

    [Test]
    public async Task Wcs10_AnEpsgCodeLibddbRefuses_IsTheRefusalOfTheParameterWithTheList()
    {
        var world = WorldThatRefusesTheOutputCrs("EPSG:999999");

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Wcs10(("RESPONSE_CRS", "EPSG:999999"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("RESPONSE_CRS");
        ex.Message.ShouldBe("The CRS 'EPSG:999999' of RESPONSE_CRS is not supported; use one of EPSG:4326, EPSG:3857, " +
                            "CRS:84 or another EPSG code");
    }

    [Test]
    public async Task Wcs20_AnEpsgCodeLibddbRefuses_IsTheRefusalOfOutputCrsWithTheList()
    {
        const string url = "http://www.opengis.net/def/crs/EPSG/0/999999";
        var world = WorldThatRefusesTheOutputCrs("EPSG:999999");

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SUBSET", "Long(10.5,10.6)"),
                ("SUBSET", "Lat(40.5,40.6)"), ("OUTPUTCRS", url))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("OUTPUTCRS");
        ex.Message.ShouldBe($"The CRS '{url}' of OUTPUTCRS is not supported; use one of EPSG:4326, EPSG:3857, " +
                            "CRS:84 or another EPSG code");
    }

    // ---- Numbers in the refusals ----

    [Test]
    [SetCulture("it-IT")]
    public void Wcs20_ASubsetOutsideTheCoverage_GivesTheExtentWithDecimalPoints()
    {
        double[] coverage = [-91.99477289722, 46.84211921, -91.99310713023, 46.8430133003];

        var outside = Should.Throw<OgcException>(() => WcsSubsetParser.Parse(["Long(10,11)"], coverage));
        var reversed = Should.Throw<OgcException>(() => WcsSubsetParser.Parse(["Lat(46.5,46.25)"], coverage));

        outside.Code.ShouldBe("InvalidSubsetting");
        outside.HttpStatusCode.ShouldBe(404);
        outside.Message.ShouldBe("subset 'Long(10,11)' is outside the coverage extent [-91.99477289722, -91.99310713023]");
        reversed.Message.ShouldBe("subset 'Lat(46.5,46.25)' has low (46.5) > high (46.25)");
    }

    // 8193 x 8193 is 67,125,249 pixels and the budget 67,108,864: both read "67.1 megapixels"
    [Test]
    [SetCulture("it-IT")]
    public async Task Wcs20_OnePixelAboveTheBudget_StatesTheSizeAndTheLimitExactly()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "2.0.1",
            Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"), ("SCALESIZE", "Long(8193),Lat(8193)"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Message.ShouldBe("The coverage would be 8193 x 8193 pixels (67,125,249), above the WCS limit of 67,108,864 " +
                            "pixels (8192 x 8192) per request. Ask for a subset or a smaller size (SCALESIZE, " +
                            "SCALEFACTOR, WIDTH, HEIGHT).");
    }

    // ---- A WCS 1.1 BoundingBox outside the coverage ----

    // The axes swapped (a client that writes longitude first in the URN of EPSG:4326), and another place: the area is
    // large enough to be above the budget, which was the refusal
    [TestCase("10.25,40.25,10.75,40.75,urn:ogc:def:crs:EPSG::4326", "[40, 10, 41, 11]")]
    [TestCase("-80,-170,-30,-100,urn:ogc:def:crs:EPSG::4326", "[40, 10, 41, 11]")]
    [TestCase("-170,-80,-100,-30,urn:ogc:def:crs:OGC:1.3:CRS84", "[10, 40, 11, 41]")]
    [SetCulture("it-IT")]
    public async Task Wcs11_ABoundingBoxWhollyOutsideTheCoverage_IsRefusedForItsPlace(string box, string extent)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync("org", "ds", "1.1.1",
            Query(("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", box))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("BoundingBox");
        ex.Message.ShouldBe($"BoundingBox '{box}' is outside the coverage extent {extent}");
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
    }

    [Test]
    public async Task Wcs11_ABoundingBoxPartlyOutsideTheCoverage_IsServed()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "40.9,10.9,41.1,11.1,urn:ogc:def:crs:EPSG::4326")));

        world.Wrapper.Invocations.Count(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion)).ShouldBe(1);
    }
}
