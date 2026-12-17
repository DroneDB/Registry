using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// WCS 1.1 follows the axis order of the CRS a request names (OWS Common 1.1): a BoundingBox in
/// urn:ogc:def:crs:EPSG::4326 is latitude first, in CRS84 longitude first, in EPSG:3857 metres east then north, and the
/// output grid is in GridBaseCRS. QGIS sends latitude first for EPSG:4326: read longitude first, its box was a strip
/// far away and QGIS drew the coverage with the axes swapped; its EPSG:3857 box in metres was read as degrees and drew
/// nothing. DescribeCoverage gives the box of the grid in each CRS it lists, in the order of that CRS. WCS 1.0 reads a
/// BBOX in EPSG:3857 in metres too.
/// </summary>
[TestFixture]
public class WcsAxisOrderTests
{
    private const string Layer = OgcContractWorld.Layer;
    private const int Width = OgcContractWorld.NativeWidth;
    private const int Height = OgcContractWorld.NativeHeight;

    // The coverage is [10, 40, 11, 41]
    private const double Dx = 1.0 / Width;
    private const double Dy = 1.0 / Height;

    private const double EarthRadius = 6378137.0;

    private static QueryCollection Query(params (string Key, string Value)[] pairs) =>
        new(pairs.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new StringValues(g.Select(p => p.Value).ToArray()),
                StringComparer.OrdinalIgnoreCase));

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static double[] Numbers(string text) =>
        [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, CultureInfo.InvariantCulture))];

    // Web Mercator, written out here so that the test does not use the code it checks
    private static double Easting(double longitude) => EarthRadius * longitude * Math.PI / 180;
    private static double Northing(double latitude) => EarthRadius * Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360));

    private static (double[] Bbox, string BboxCrs, int Width, int Height, string? OutputCrs) Rendered(OgcContractWorld world)
    {
        var call = world.Wrapper.Invocations.Last(i => i.Method.Name == "RenderRasterRegion");
        return (call.Arguments[1].ShouldBeOfType<double[]>(), call.Arguments[2].ShouldBeOfType<string>(),
            call.Arguments[3].ShouldBeOfType<int>(), call.Arguments[4].ShouldBeOfType<int>(), (string?)call.Arguments[7]);
    }

    private static void ShouldBeBox(double[] actual, double[] expected, double tolerance)
    {
        actual.Length.ShouldBe(4);
        for (var i = 0; i < 4; i++) actual[i].ShouldBe(expected[i], tolerance, $"coordinate {i}");
    }

    private static async Task<XDocument> Describe11(OgcContractWorld world) =>
        XDocument.Parse(await world.Wcs().DescribeCoverageAsync("org", "ds", "1.1.1", Layer));

    private static double[] Box(XDocument described, string crs)
    {
        var box = described.Descendants().Single(e => e.Name.LocalName == "BoundingBox" && (string?)e.Attribute("crs") == crs);
        var low = Numbers(box.Elements().Single(e => e.Name.LocalName == "LowerCorner").Value);
        var high = Numbers(box.Elements().Single(e => e.Name.LocalName == "UpperCorner").Value);
        return [low[0], low[1], high[0], high[1]];
    }

    // ---- DescribeCoverage 1.1 ----

    [Test]
    public async Task Wcs11_DescribeCoverage_ListsCrs84First_ThenEpsg4326AndWebMercator()
    {
        var described = await Describe11(new OgcContractWorld());

        described.Descendants().Where(e => e.Name.LocalName == "SupportedCRS").Select(e => e.Value).ShouldBe(
            ["urn:ogc:def:crs:OGC:1.3:CRS84", "urn:ogc:def:crs:EPSG::4326", "urn:ogc:def:crs:EPSG::3857"]);
        described.Descendants().Where(e => e.Name.LocalName == "BoundingBox").Select(e => (string?)e.Attribute("crs"))
            .ShouldBe(["urn:ogc:def:crs:OGC:1.3:CRS84", "urn:ogc:def:crs:EPSG::4326", "urn:ogc:def:crs:EPSG::3857"]);
    }

    [Test]
    public async Task Wcs11_DescribeCoverage_GivesTheBoxOfTheGridPoints_InTheAxisOrderOfEachCrs()
    {
        var described = await Describe11(new OgcContractWorld());
        double[] gridPoints = [10 + Dx / 2, 40 + Dy / 2, 11 - Dx / 2, 41 - Dy / 2];

        ShouldBeBox(Box(described, "urn:ogc:def:crs:OGC:1.3:CRS84"), gridPoints, 1e-12);
        // Latitude first
        ShouldBeBox(Box(described, "urn:ogc:def:crs:EPSG::4326"),
            [gridPoints[1], gridPoints[0], gridPoints[3], gridPoints[2]], 1e-12);
        // Metres, easting first
        ShouldBeBox(Box(described, "urn:ogc:def:crs:EPSG::3857"),
            [Easting(gridPoints[0]), Northing(gridPoints[1]), Easting(gridPoints[2]), Northing(gridPoints[3])], 1e-6);
    }

    // ---- GetCoverage 1.1 ----

    [Test]
    public async Task Wcs11_ABoundingBoxInEpsg4326_IsReadLatitudeFirst()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "40.25,10.5,40.75,10.75,urn:ogc:def:crs:EPSG::4326")));

        var (bbox, crs, width, height, output) = Rendered(world);
        ShouldBeBox(bbox, [10.5, 40.25, 10.75, 40.75], 1e-12);
        crs.ShouldBe("EPSG:4326");
        (width, height).ShouldBe(((int)Math.Round(0.25 * Width), (int)Math.Round(0.5 * Height)));
        output.ShouldBeNull();
    }

    [TestCase("urn:ogc:def:crs:OGC:1.3:CRS84")]
    [TestCase("urn:ogc:def:crs:OGC::CRS84")]
    [TestCase("urn:ogc:def:crs:CRS::84")] // what QGIS writes for crs=CRS:84
    [TestCase("EPSG:4326")]
    public async Task Wcs11_ABoundingBoxInCrs84OrAShortCode_IsReadLongitudeFirst(string crs)
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", $"10.5,40.25,10.75,40.75,{crs}")));

        var rendered = Rendered(world);
        ShouldBeBox(rendered.Bbox, [10.5, 40.25, 10.75, 40.75], 1e-12);
        rendered.BboxCrs.ShouldBe("EPSG:4326");
    }

    // What QGIS sends for crs=EPSG:4326: its view extent shrunk to the centres of the outer cells, latitude first,
    // GridBaseCRS EPSG:4326 and a 2dSimpleGrid whose offsets are latitude (negative) then longitude. It checks the answer
    // is the size it asked for, over its view extent
    [Test]
    public async Task Wcs11_TheRequestOfQgisInEpsg4326_IsItsViewExtentAtItsSize()
    {
        var world = new OgcContractWorld();
        var described = await Describe11(world);
        // QGIS takes the extent in EPSG:4326 from the box of that CRS, which it turns longitude first
        var box = Box(described, "urn:ogc:def:crs:EPSG::4326");
        double[] view = [box[1], box[0], box[3], box[2]];
        const int asked = 10;
        var xRes = (view[2] - view[0]) / asked;
        var yRes = (view[3] - view[1]) / asked;
        double[] centres = [view[0] + xRes / 2, view[1] + yRes / 2, view[2] - xRes / 2, view[3] - yRes / 2];

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("IDENTIFIER", Layer), ("FORMAT", "image/tiff"),
            ("BOUNDINGBOX", $"{Text(centres[1])},{Text(centres[0])},{Text(centres[3])},{Text(centres[2])},urn:ogc:def:crs:EPSG::4326"),
            ("GRIDBASECRS", "urn:ogc:def:crs:EPSG::4326"),
            ("GRIDCS", "urn:ogc:def:cs:OGC:0.0:Grid2dSquareCS"),
            ("GRIDTYPE", "urn:ogc:def:method:WCS:1.1:2dSimpleGrid"),
            ("GRIDORIGIN", $"{Text(centres[3])},{Text(centres[0])}"),
            ("GRIDOFFSETS", $"{Text(-yRes)},{Text(xRes)}")));

        var (bbox, crs, width, height, _) = Rendered(world);
        (width, height).ShouldBe((asked, asked));
        crs.ShouldBe("EPSG:4326");
        ShouldBeBox(bbox, view, 1e-12);
    }

    // What QGIS sends for crs=EPSG:3857: metres, GridBaseCRS EPSG:3857; the output is that grid in Web Mercator
    [Test]
    public async Task Wcs11_ABoundingBoxInWebMercator_IsReadInMetres_AndTheGridIsInIt()
    {
        var world = new OgcContractWorld();
        double[] view = [Easting(10.25), Northing(40.25), Easting(10.75), Northing(40.75)];
        const int asked = 400;
        var xRes = (view[2] - view[0]) / asked;
        var yRes = (view[3] - view[1]) / asked;
        double[] centres = [view[0] + xRes / 2, view[1] + yRes / 2, view[2] - xRes / 2, view[3] - yRes / 2];

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("IDENTIFIER", Layer), ("FORMAT", "image/tiff"),
            ("BOUNDINGBOX", $"{string.Join(",", centres.Select(Text))},urn:ogc:def:crs:EPSG::3857"),
            ("GRIDBASECRS", "urn:ogc:def:crs:EPSG::3857"),
            ("GRIDTYPE", "urn:ogc:def:method:WCS:1.1:2dSimpleGrid"),
            ("GRIDOFFSETS", $"{Text(xRes)},{Text(-yRes)}")));

        var (bbox, crs, width, height, output) = Rendered(world);
        crs.ShouldBe("EPSG:3857");
        output.ShouldBeNull("the output is in the CRS of the box, Web Mercator");
        (width, height).ShouldBe((asked, asked));
        ShouldBeBox(bbox, view, 1e-6);
    }

    [Test]
    public async Task Wcs11_ABoundingBoxInWebMercatorWithoutAGrid_HasTheNativeSizeOfItsRegion()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", $"{Text(Easting(10))},{Text(Northing(40))},{Text(Easting(10.5))},{Text(Northing(40.5))}," +
                            "urn:ogc:def:crs:EPSG::3857")));

        var (_, crs, width, height, _) = Rendered(world);
        crs.ShouldBe("EPSG:3857");
        (width, height).ShouldBe((Width / 2, Height / 2));
    }

    // A box in EPSG:4326 whose grid is asked in Web Mercator: the box is converted, the offsets are metres
    [Test]
    public async Task Wcs11_AGridBaseCrsOtherThanTheBox_IsTheCrsOfTheOutput()
    {
        var world = new OgcContractWorld();
        var xRes = (Easting(10.75) - Easting(10.25)) / 100;
        var yRes = (Northing(40.75) - Northing(40.25)) / 100;

        await world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "40.25,10.25,40.75,10.75,urn:ogc:def:crs:EPSG::4326"),
            ("GridBaseCRS", "urn:ogc:def:crs:EPSG::3857"),
            ("GridOffsets", $"{Text(xRes)},{Text(-yRes)}")));

        var (bbox, crs, width, height, _) = Rendered(world);
        crs.ShouldBe("EPSG:3857");
        // The box is that of the grid points: the region is half a pixel more on every side
        ShouldBeBox(bbox, [Easting(10.25) - xRes / 2, Northing(40.25) - yRes / 2, Easting(10.75) + xRes / 2,
            Northing(40.75) + yRes / 2], 1e-6);
        (width, height).ShouldBe((101, 101));
    }

    [TestCase("BoundingBox", "40,10,41,11,urn:ogc:def:crs:EPSG::32633", null)]
    [TestCase("GridBaseCRS", "40,10,41,11,urn:ogc:def:crs:EPSG::4326", "urn:ogc:def:crs:EPSG::2056")]
    public async Task Wcs11_ACrsThatIsNotSupported_IsRefusedWithTheSupportedOnes(string parameter, string box,
        string? gridBase)
    {
        var world = new OgcContractWorld();
        (string, string)[] pairs = gridBase == null
            ? [("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", box)]
            : [("Identifier", Layer), ("FORMAT", "image/tiff"), ("BoundingBox", box), ("GridBaseCRS", gridBase)];

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync("org", "ds", "1.1.1", Query(pairs)));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(parameter);
        ex.Message.ShouldContain("urn:ogc:def:crs:OGC:1.3:CRS84");
    }

    // ---- GetCoverage 1.0 ----

    [Test]
    public async Task Wcs10_ABboxInWebMercator_IsReadInMetres()
    {
        var world = new OgcContractWorld();
        double[] view = [Easting(10.25), Northing(40.25), Easting(10.75), Northing(40.75)];

        await world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"),
            ("CRS", "EPSG:3857"), ("RESPONSE_CRS", "EPSG:3857"), ("BBOX", string.Join(",", view.Select(Text))),
            ("WIDTH", "565"), ("HEIGHT", "443")));

        var (bbox, crs, width, height, output) = Rendered(world);
        crs.ShouldBe("EPSG:3857");
        output.ShouldBe("EPSG:3857");
        (width, height).ShouldBe((565, 443));
        ShouldBeBox(bbox, view, 1e-6);
    }

    [Test]
    public async Task Wcs10_ABboxInEpsg4326_IsLongitudeFirst()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "1.0.0", Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"),
            ("CRS", "EPSG:4326"), ("BBOX", "10.5,40.25,10.75,40.75"), ("WIDTH", "100"), ("HEIGHT", "100")));

        var rendered = Rendered(world);
        rendered.BboxCrs.ShouldBe("EPSG:4326");
        ShouldBeBox(rendered.Bbox, [10.5, 40.25, 10.75, 40.75], 1e-12);
    }

    // ---- The CRS references ----

    [TestCase("urn:ogc:def:crs:EPSG::4326", "EPSG:4326", true)]
    [TestCase("urn:ogc:def:crs:EPSG:6.6:4326", "EPSG:4326", true)]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/4326", "EPSG:4326", true)]
    [TestCase("EPSG:4326", "EPSG:4326", false)]
    [TestCase("urn:ogc:def:crs:OGC:1.3:CRS84", "EPSG:4326", false)]
    [TestCase("urn:ogc:def:crs:OGC::CRS84", "EPSG:4326", false)]
    [TestCase("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "EPSG:4326", false)]
    [TestCase("CRS:84", "EPSG:4326", false)]
    [TestCase("CRS84", "EPSG:4326", false)]
    [TestCase("urn:ogc:def:crs:CRS::84", "EPSG:4326", false)]
    [TestCase("urn:ogc:def:crs:EPSG::3857", "EPSG:3857", false)]
    [TestCase("EPSG:3857", "EPSG:3857", false)]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/3857", "EPSG:3857", false)]
    public void Parse_GivesTheCrsAndTheOrderOfItsReference(string reference, string code, bool latitudeFirst)
    {
        var crs = OgcCrs.Parse(reference).ShouldNotBeNull();

        crs.Code.ShouldBe(code);
        crs.LatitudeFirst.ShouldBe(latitudeFirst);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("urn:ogc:def:crs:EPSG::32633")]
    [TestCase("EPSG:2056")]
    [TestCase("urn:ogc:def:crs:OGC::imageCRS")]
    [TestCase("nonsense")]
    public void Parse_OfACrsThatIsNotSupported_IsNull(string? reference) => OgcCrs.Parse(reference).ShouldBeNull();

    [Test]
    public void Project_BetweenWgs84AndWebMercator_IsExactBothWays()
    {
        double[] wgs84 = [-91.99477289722, 46.84211896052, -91.99310713023, 46.8430133003];

        var metres = OgcCrs.Crs84.Project(wgs84, OgcCrs.WebMercator);

        ShouldBeBox(metres, [Easting(wgs84[0]), Northing(wgs84[1]), Easting(wgs84[2]), Northing(wgs84[3])], 1e-6);
        ShouldBeBox(OgcCrs.WebMercator.Project(metres, OgcCrs.Crs84), wgs84, 1e-12);
    }
}
