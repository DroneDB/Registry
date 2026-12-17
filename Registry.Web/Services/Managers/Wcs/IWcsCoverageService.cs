using System;
using System.Collections.Generic;

namespace Registry.Web.Services.Managers.Wcs;

/// <summary>Probed raster metadata used by every WCS describe / grid synthesis.</summary>
/// <param name="Width">The width of the raster in pixels (0 when unknown).</param>
/// <param name="Height">The height of the raster in pixels (0 when unknown).</param>
/// <param name="BandCount">The number of bands of the raster, its own alpha band included.</param>
/// <param name="BandNames">The names the raster info gives its bands, in order; it can leave out the alpha band.</param>
/// <param name="NativeCrs">The CRS of the raster.</param>
/// <param name="ColorInterpretations">The colour interpretation of each band of <paramref name="BandNames"/>, in the
/// same order (empty when the raster info gives none): a sensor profile can name a band that is the alpha band of the
/// raster, which only its colour interpretation tells.</param>
public sealed record WcsRasterInfo(int Width, int Height, int BandCount, IReadOnlyList<string> BandNames,
    string NativeCrs = "", IReadOnlyList<string>? ColorInterpretations = null)
{
    public static WcsRasterInfo Empty { get; } = new(0, 0, 0, [], "");
}


/// <summary>
/// The native pixel grid of a coverage in WGS 84 degrees: its size and the size of one pixel. DescribeCoverage of WCS 1.0,
/// 1.1 and 2.0 writes it and GetCoverage derives the size of a subset from it (FR-SHR-02, FR-XC-31).
/// </summary>
public readonly record struct WcsGrid(int Width, int Height, double Dx, double Dy)
{
    /// <summary>
    /// The size, in pixels, of the part of the grid that <paramref name="bbox"/> (<c>[minLon, minLat, maxLon, maxLat]</c>)
    /// covers: the span over the pixel size, rounded to the nearest whole number of pixels, half a pixel up, at least one
    /// pixel on each axis. The rounding is what makes a box that a client computes from the grid (the origin and the
    /// offsets of DescribeCoverage, n pixels wide) n pixels: its span is n pixels give or take the error of its
    /// floating-point arithmetic; the extent of the coverage is the grid size.
    /// <para>
    /// A span within <see cref="SnapTolerancePixels"/> of a whole or a half number of pixels is that number before it is
    /// rounded. A client that places the grid half a pixel off ours (one that reads the origin as the outer corner, or
    /// kept the description of a server that wrote it there) asks for strips n pixels long, except those at an edge of
    /// the coverage, where it clips the box to the envelope and the span is n - 1/2 pixels: GDAL asks a 5120-pixel strip
    /// of brighton-beach as 5119.49999998 columns and refuses 5119. Half a pixel is n pixels, whichever side of the half
    /// the arithmetic of the client and ours land.
    /// </para>
    /// </summary>
    public (int Width, int Height) SizeOf(double[] bbox) =>
        (Pixels(bbox[2] - bbox[0], Dx), Pixels(bbox[3] - bbox[1], Dy));

    /// <summary>
    /// How far, in pixels, a span can be from a whole or a half number of pixels and still be that number
    /// (<see cref="SizeOf"/>). The error of the arithmetic of a box computed from the grid is a few units of the last
    /// place of a coordinate: 3e-14 degrees at a longitude of 180, 3e-5 pixels for a grid of 1 mm (9e-9 degrees), and
    /// 2e-8 pixels for brighton-beach (3.3e-7 degrees). A thousandth of a pixel is far above that and far below any
    /// subset a client means: one that is not the grid's, a third or two thirds of a pixel, keeps the plain rounding.
    /// </summary>
    internal const double SnapTolerancePixels = 1e-3;

    private static int Pixels(double span, double pixelSize)
    {
        var pixels = span / pixelSize;
        var nearestHalf = Math.Round(pixels * 2) / 2;
        if (Math.Abs(pixels - nearestHalf) <= SnapTolerancePixels) pixels = nearestHalf;
        return Math.Max(1, (int)Math.Round(pixels, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// The position of the first grid point, the centre of the top-left pixel of the coverage whose extent is
    /// <paramref name="bbox"/>: the origin of a GML RectifiedGrid (WCS 1.0 and 2.0) and the GridOrigin of WCS 1.1, which
    /// clients (GDAL, QGIS) read as the centre of the first cell. The envelopes and bounding boxes stay the outer extent.
    /// </summary>
    public (double Lon, double Lat) FirstCellCentre(double[] bbox) => (bbox[0] + Dx / 2, bbox[3] - Dy / 2);
}
