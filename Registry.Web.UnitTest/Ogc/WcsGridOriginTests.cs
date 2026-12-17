using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Registry.Web.Services.Managers.Wcs;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// The origin of the grid DescribeCoverage writes is the centre of the first cell, the position GML gives a grid point
/// and the one GDAL and QGIS read: with the outer corner there, GDAL moved the coverage half a pixel and asked WCS 2.0.1
/// for a subset half a pixel short of the grid (5119 columns of a 5120-pixel raster, which it refused). The envelopes
/// stay the outer extent, and a client that reads the whole coverage strip by strip, as GDAL does, gets the pixels of
/// the grid.
/// </summary>
[TestFixture]
public class WcsGridOriginTests
{
    private const string Layer = OgcContractWorld.Layer;
    private const int Width = OgcContractWorld.NativeWidth;
    private const int Height = OgcContractWorld.NativeHeight;

    // The coverage is [10, 40, 11, 41]
    private const double Dx = 1.0 / Width;
    private const double Dy = 1.0 / Height;

    // gdal_translate reads a WCS coverage in strips of the block height, the full width each
    private const int StripRows = 512;

    private static QueryCollection Query(params (string Key, string Value)[] pairs) =>
        new(pairs.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new StringValues(g.Select(p => p.Value).ToArray()),
                StringComparer.OrdinalIgnoreCase));

    private static double[] Numbers(string text) =>
        [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, CultureInfo.InvariantCulture))];

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static XElement Single(XDocument document, string localName) =>
        document.Descendants().Single(e => e.Name.LocalName == localName);

    private static (double[] Bbox, int Width, int Height) Rendered(OgcContractWorld world)
    {
        var call = world.Wrapper.Invocations.Last(i => i.Method.Name == "RenderRasterRegion");
        return (call.Arguments[1].ShouldBeOfType<double[]>(), call.Arguments[3].ShouldBeOfType<int>(),
            call.Arguments[4].ShouldBeOfType<int>());
    }

    // GDAL's geotransform of a GML RectifiedGrid: the origin is the centre of the first cell, so the top-left corner of
    // the raster is half an offset before it (WCSDataset::SetGeometry, WCSParseGMLCoverage)
    private static (double X0, double Y0, double Px, double Py) GdalGeoTransform(XElement grid)
    {
        var origin = Numbers(grid.Descendants().Single(e => e.Name.LocalName == "pos").Value);
        var offsets = grid.Descendants().Where(e => e.Name.LocalName == "offsetVector").Select(e => Numbers(e.Value))
            .ToArray();
        var px = offsets[0][0];
        var py = offsets[1][1];
        return (origin[0] - px / 2, origin[1] - py / 2, px, py);
    }

    [TestCase("2.0.1")]
    [TestCase("1.0.0")]
    public async Task DescribeCoverage_TheOriginIsTheCentreOfTheFirstCell_AndTheEnvelopeTheOuterExtent(string version)
    {
        var world = new OgcContractWorld();

        var described = XDocument.Parse(await world.Wcs().DescribeCoverageAsync("org", "ds", version, Layer));

        var origin = Numbers(Single(described, "origin").Descendants().Single(e => e.Name.LocalName == "pos").Value);
        origin[0].ShouldBe(10 + Dx / 2, 1e-12);
        origin[1].ShouldBe(41 - Dy / 2, 1e-12);

        // The envelope of the coverage is the outer edges of its outer pixels
        var envelope = Single(described, "Envelope").Elements().Select(e => Numbers(e.Value)).ToArray();
        envelope[0].ShouldBe([10.0, 40.0]);
        envelope[1].ShouldBe([11.0, 41.0]);
    }

    [Test]
    public async Task DescribeCoverage_TheThreeVersions_HaveTheSameFirstGridPoint()
    {
        var world = new OgcContractWorld();
        var wcs = world.Wcs();

        double[] Origin(XDocument d) => Numbers(Single(d, "origin").Descendants().Single(e => e.Name.LocalName == "pos").Value);
        var v20 = Origin(XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "2.0.1", Layer)));
        var v10 = Origin(XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "1.0.0", Layer)));
        var v11 = Numbers(Single(XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "1.1.1", Layer)),
            "GridOrigin").Value);

        v20.ShouldBe(v10);
        v20.ShouldBe(v11);
    }

    // What gdal_translate "WCS:...?version=2.0.1&coverage=..." asks: the geotransform from the description, then for each
    // strip the outer edges of its pixels as SUBSET, and it refuses an answer that is not the size of the strip
    [Test]
    public async Task Wcs20_TheStripsGdalAsksFromTheDescription_AreTheRowsOfTheGrid_AtTheirSize()
    {
        var world = new OgcContractWorld();
        var wcs = world.Wcs();
        var described = XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "2.0.1", Layer));
        var (x0, y0, px, py) = GdalGeoTransform(Single(described, "RectifiedGrid"));

        foreach (var row in new[] { 0, StripRows * 4, Height - StripRows })
        {
            double[] edges = [x0, y0 + (row + StripRows) * py, x0 + Width * px, y0 + row * py];

            await wcs.GetCoverageAsync("org", "ds", "2.0.1", Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"),
                ("SUBSET", $"Long({Text(edges[0])},{Text(edges[2])})"),
                ("SUBSET", $"Lat({Text(edges[1])},{Text(edges[3])})")));

            var (bbox, width, height) = Rendered(world);
            (width, height).ShouldBe((Width, StripRows), $"the strip at row {row}");
            bbox[0].ShouldBe(10, 1e-12);
            bbox[2].ShouldBe(11, 1e-12);
            bbox[3].ShouldBe(41 - row * Dy, 1e-12);
            bbox[1].ShouldBe(41 - (row + StripRows) * Dy, 1e-12);
        }
    }

    // gdal_translate "WCS:...?version=1.0.0&coverage=...": the outer edges of the strip as BBOX, its size as WIDTH and
    // HEIGHT. With the origin at the outer corner, the box was half a pixel west and north of the pixels of the strip
    [Test]
    public async Task Wcs10_TheStripsGdalAsksFromTheDescription_AreTheRowsOfTheGrid()
    {
        var world = new OgcContractWorld();
        var wcs = world.Wcs();
        var described = XDocument.Parse(await wcs.DescribeCoverageAsync("org", "ds", "1.0.0", Layer));
        var (x0, y0, px, py) = GdalGeoTransform(Single(described, "RectifiedGrid"));

        const int row = StripRows * 2;
        double[] edges = [x0, y0 + (row + StripRows) * py, x0 + Width * px, y0 + row * py];
        await wcs.GetCoverageAsync("org", "ds", "1.0.0", Query(("COVERAGE", Layer), ("FORMAT", "GeoTIFF"),
            ("CRS", "EPSG:4326"), ("BBOX", string.Join(",", edges.Select(Text))),
            ("WIDTH", Width.ToString(CultureInfo.InvariantCulture)),
            ("HEIGHT", StripRows.ToString(CultureInfo.InvariantCulture))));

        var (bbox, width, height) = Rendered(world);
        (width, height).ShouldBe((Width, StripRows));
        bbox[0].ShouldBe(10, 1e-12);
        bbox[2].ShouldBe(11, 1e-12);
        bbox[3].ShouldBe(41 - row * Dy, 1e-12);
        bbox[1].ShouldBe(41 - (row + StripRows) * Dy, 1e-12);
    }

    [Test]
    public async Task Wcs20_ASubsetThatIsTheExtentOfTheCoverage_IsTheGridSize()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync("org", "ds", "2.0.1", Query(("COVERAGEID", Layer), ("FORMAT", "image/tiff"),
            ("SUBSET", "Long(10,11)"), ("SUBSET", "Lat(40,41)")));

        var (_, width, height) = Rendered(world);
        (width, height).ShouldBe((Width, Height));
    }

    [Test]
    public void SizeOf_IsTheNearestWholeNumberOfPixels()
    {
        var grid = new WcsGrid(1000, 500, 0.001, 0.002);

        // A box computed from the grid, with the error of floating-point arithmetic either way
        grid.SizeOf([0, 0, 0.512 + 1e-12, 1.0 - 1e-12]).ShouldBe((512, 500));
        grid.SizeOf([0, 0, 0.512 - 1e-12, 1.0 + 1e-12]).ShouldBe((512, 500));
        // Half a pixel and more is one more pixel (spans that are exact binary fractions)
        new WcsGrid(100, 100, 0.25, 0.5).SizeOf([0, 0, 3.125, 0.7]).ShouldBe((13, 1));
    }
}
