using System;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using Registry.Web.Services.Managers.Wcs;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// The size of a WCS 2.0 subset is the number of pixels GDAL expects for it, whichever half-pixel convention the client
/// placed the grid with. GDAL reads a coverage in strips of 512 rows, asks each as a SUBSET (the outer edges of the
/// strip's pixels by its geotransform, clipped to the envelope) and refuses an answer of any other size. A client whose
/// grid is half a pixel off ours (it read the origin as the outer corner, or kept the description of a server that wrote
/// the corner there) asks the strips at an edge of the coverage n - 1/2 pixels long, and the arithmetic puts that span a
/// hair either side of the half. The grids are those of the orthophotos of brighton-beach, caliterra and aukerman.
/// </summary>
[TestFixture]
public class WcsSubsetHalfPixelTests
{
    private const int StripRows = 512;

    // [minLon, minLat, maxLon, maxLat] of the coverage and the size of its raster
    private static readonly double[] Brighton = [-91.99477289722, 46.84211896052, -91.99310713023, 46.8430133003];
    private static readonly double[] Caliterra = [-98.09103826006, 30.17040706833, -98.08921414207, 30.17211432868];
    private static readonly double[] Aukerman = [-81.75439362623, 41.30296789322, -81.75022189939, 41.30549132211];

    private static IEnumerable<TestCaseData> Coverages()
    {
        yield return new TestCaseData(Brighton, 5120, 4096).SetArgDisplayNames("brighton-beach 5120x4096");
        yield return new TestCaseData(Caliterra, 5632, 6144).SetArgDisplayNames("caliterra 5632x6144");
        yield return new TestCaseData(Aukerman, 12544, 10240).SetArgDisplayNames("aukerman 12544x10240");
    }

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static (int Width, int Height) SizeOfSubset(double[] coverage, int width, int height, string lon, string lat)
    {
        var grid = WcsCoverageService.NativeGrid(new WcsRasterInfo(width, height, 4, []), coverage);
        var bbox = WcsSubsetParser.Parse([lon, lat], coverage).ShouldNotBeNull();
        return grid.SizeOf(bbox);
    }

    // What GDAL asks for the block (col, row, cols, rows) of a grid whose top-left corner it places at (x0, y0): the
    // outer edges of the block's pixels, clipped to the envelope of the coverage
    private static (string Lon, string Lat) GdalSubset(double[] coverage, double x0, double y0, double px, double py,
        int col, int row, int cols, int rows)
    {
        var west = Math.Max(coverage[0], x0 + col * px);
        var east = Math.Min(coverage[2], x0 + (col + cols) * px);
        var south = Math.Max(coverage[1], y0 - (row + rows) * py);
        var north = Math.Min(coverage[3], y0 - row * py);
        return ($"Long({Text(west)},{Text(east)})", $"Lat({Text(south)},{Text(north)})");
    }

    // The exact SUBSETs gdal_translate sent for the first strip of brighton-beach from a description cached when the
    // origin of the grid was its outer corner: 5119.49999998 columns and 511.50000002 rows by the grid
    [Test]
    public void TheFirstStripGdalAsksFromAGridHalfAPixelOff_IsTheStrip()
    {
        SizeOfSubset(Brighton, 5120, 4096,
                "Long(-91.99477289722,-91.993107292902565)", "Lat(46.842901616999832,46.8430133003)")
            .ShouldBe((5120, 512));
    }

    // The same strip from the description of the grid as it is (the origin at the centre of the first cell)
    [Test]
    public void TheFirstStripGdalAsksFromTheGrid_IsTheStrip()
    {
        SizeOfSubset(Brighton, 5120, 4096,
                "Long(-91.994772897220003,-91.993107130230001)", "Lat(46.842901507827499,46.843013300300001)")
            .ShouldBe((5120, 512));
        SizeOfSubset(Brighton, 5120, 4096,
                "Long(-91.994772897220003,-91.993107130230001)", "Lat(46.842677922882501,46.842789715354996)")
            .ShouldBe((5120, 512));
    }

    [Test]
    public void TheWholeCoverage_IsTheGrid()
    {
        SizeOfSubset(Brighton, 5120, 4096, "Long(-91.99477289722,-91.99310713023)", "Lat(46.84211896052,46.8430133003)")
            .ShouldBe((5120, 4096));
    }

    // Every strip and edge block GDAL asks, with its grid where we place it, half a pixel west and north (the origin
    // read as the outer corner) and half a pixel east and south (the centre of the first cell read as its corner)
    [TestCaseSource(nameof(Coverages))]
    public void EveryBlockGdalAsks_InEitherHalfPixelConvention_IsTheBlock(double[] coverage, int width, int height)
    {
        var px = (coverage[2] - coverage[0]) / width;
        var py = (coverage[3] - coverage[1]) / height;
        var blocks = new (int Col, int Row, int Cols, int Rows)[]
        {
            (0, 0, width, StripRows), (0, StripRows, width, StripRows), (0, 2 * StripRows, width, StripRows),
            (0, height / 2, width, StripRows), (0, height - StripRows, width, StripRows),
            (0, height - 100, width, 100), (width - 256, 0, 256, 256), (width - 256, height - 256, 256, 256),
            (0, 0, width, height)
        };

        foreach (var shift in new[] { 0.0, -0.5, 0.5 })
        {
            // GDAL's geotransform: the origin it read, less half a pixel (the origin of a GML grid is a cell centre)
            var originLon = coverage[0] + (0.5 + shift) * px;
            var originLat = coverage[3] - (0.5 + shift) * py;
            var x0 = double.Parse(Text(originLon), CultureInfo.InvariantCulture) - px / 2;
            var y0 = double.Parse(Text(originLat), CultureInfo.InvariantCulture) + py / 2;

            foreach (var (col, row, cols, rows) in blocks)
            {
                var (lon, lat) = GdalSubset(coverage, x0, y0, px, py, col, row, cols, rows);
                SizeOfSubset(coverage, width, height, lon, lat)
                    .ShouldBe((cols, rows), $"block ({col}, {row}, {cols}, {rows}) of a grid shifted {shift} px: {lon} {lat}");
            }
        }
    }

    // A subset that is not on the grid keeps the rounding to the nearest pixel, half a pixel up
    [TestCase(10.3, 10)]
    [TestCase(10.7, 11)]
    [TestCase(10.5, 11)]
    [TestCase(10.498, 10)]
    [TestCase(10.4999999, 11)]
    [TestCase(10.0000001, 10)]
    [TestCase(9.9999999, 10)]
    [TestCase(0.3, 1)]
    public void ASubsetWithinACell_IsTheNearestWholeNumberOfPixels(double pixels, int expected)
    {
        var grid = new WcsGrid(100, 100, 3.25345115234632e-07, 2.18344672852505e-07);
        var west = -91.99477289722;
        var south = 46.84211896052;

        grid.SizeOf([west, south, west + pixels * grid.Dx, south + pixels * grid.Dy]).ShouldBe((expected, expected));
    }
}
