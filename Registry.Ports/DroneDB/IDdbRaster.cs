using System;
using System.Collections.Generic;
using System.Threading;

namespace Registry.Ports.DroneDB;

/// <summary>
/// Raster analysis and visualization: tiles, thumbnails, raster info/stats, export, borders
/// masking, multispectral merge and raster alignment.
/// </summary>
public interface IDdbRaster
{
    byte[] GenerateThumbnail(string imagePath, int size);

    /// <summary>Generate a tile with a specific raster output format ("png" or "jpeg").</summary>
    byte[] GenerateTile(string inputPath, int tz, int tx, int ty, bool retina, string inputPathHash, string outputFormat);

    /// <summary>
    /// Get raster info including bands, detected sensor, and presets, and <c>indexLayer</c>: the spectral
    /// indices the raster can render as a map layer (<see cref="RasterIndexLayer"/>)
    /// </summary>
    string GetRasterInfo(string path);

    /// <summary>
    /// Get raster statistics and histogram for a band or formula
    /// </summary>
    string GetRasterMetadata(string path, string? formula = null, string? bandFilter = null);

    /// <summary>
    /// Generate thumbnail with extended visualization params
    /// </summary>
    byte[] GenerateThumbnailEx(string imagePath, int size, string? preset = null,
        string? bands = null, string? formula = null, string? bandFilter = null,
        string? colormap = null, string? rescale = null);

    /// <summary>
    /// Generate thumbnail with extended visualization params and a NoData value that replaces the one of the bands
    /// (FR-RAS-31): a pixel equal to it is transparent and out of the stretch.
    /// </summary>
    byte[] GenerateThumbnailEx(string imagePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, double? nodata);

    /// <summary>
    /// Generate thumbnail with extended visualization params and the options of the render: the NoData value
    /// (FR-RAS-31) and the unit of the rescale of a thermal formula (<see cref="RasterAnalysisOptions.RescaleUnit"/>,
    /// D-022).
    /// </summary>
    byte[] GenerateThumbnailEx(string imagePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, RasterAnalysisOptions? options);

    /// <summary>
    /// Generate a tile with extended visualization params and the options of the render: the NoData value and the unit
    /// of the rescale of a thermal formula (<see cref="RasterAnalysisOptions.RescaleUnit"/>), null for none. libddb
    /// encodes the tile once in <paramref name="format"/> (<c>png</c>, <c>jpeg</c>, <c>webp</c>, as
    /// <see cref="GenerateTile"/> takes it), so the bytes are served as they come.
    /// </summary>
    byte[] GenerateTileEx(string inputPath, int tz, int tx, int ty, bool retina, string inputPathHash,
        string? preset, string? bands, string? formula, string? bandFilter, string? colormap, string? rescale,
        RasterAnalysisOptions? options, string format);

    /// <summary>
    /// Validate merge-multispectral inputs
    /// </summary>
    string ValidateMergeMultispectral(string[] paths);

    /// <summary>
    /// Preview merge-multispectral result
    /// </summary>
    byte[] PreviewMergeMultispectral(string[] paths, string? previewBands = null, int thumbSize = 512);

    /// <summary>
    /// Merge single-band rasters into a multi-band GeoTIFF. An output that exists is replaced only with
    /// <paramref name="overwrite"/>, in one rename once the merge is complete (a failed call leaves it as it was);
    /// without it, libddb refuses it.
    /// </summary>
    void MergeMultispectral(string[] paths, string outputCog, bool overwrite = false);

    /// <summary>
    /// Validate that source and reference rasters are compatible for alignment
    /// </summary>
    string ValidateAlignRaster(string sourcePath, string referencePath);

    /// <summary>
    /// Align a source GeoTIFF to a reference GeoTIFF and write the aligned GeoTIFF. An output that exists is replaced
    /// only with <paramref name="overwrite"/>, in one rename once it is complete (a failed call leaves it as it was);
    /// without it, libddb refuses it.
    /// </summary>
    string AlignRaster(string sourcePath, string referencePath, string outputPath, string mode = "similarity",
        bool overwrite = false);

    /// <summary>
    /// Export raster with visualization params applied as GeoTIFF
    /// </summary>
    void ExportRaster(string inputPath, string outputPath,
        string? preset = null, string? bands = null, string? formula = null,
        string? bandFilter = null, string? colormap = null, string? rescale = null);

    /// <summary>
    /// Export raster with visualization params applied as GeoTIFF using the
    /// block-windowed implementation (bounded peak memory), reporting incremental
    /// progress and honoring cooperative cancellation.
    /// </summary>
    void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize,
        Action<double, string?>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Get raster value info (min/max/unit/dimensions), including thermal calibration if applicable
    /// </summary>
    string GetRasterValueInfo(string path);

    /// <summary>
    /// <see cref="GetRasterValueInfo(string)"/> with the options of the values: the exact range of the pixels
    /// that have a value in the units of the band, the NoData value that applies (<c>nodata</c>, <c>nodataInvalid</c>), the
    /// pixel counts for the export estimate and the default <c>stretch</c> (D-041).
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">A formula that does not exist or that the raster cannot compute.</exception>
    string GetRasterValueInfo(string path, RasterAnalysisOptions? options);

    /// <summary>
    /// <see cref="GetRasterValueInfo(string, RasterAnalysisOptions?)"/> of the file of the entry
    /// <paramref name="entryPath"/> (dataset-relative), with the same output: the exact statistics of a GeoRaster are
    /// those its COG build counted in the uploaded file when the build kept them
    /// (<see cref="BuildArtifact.SourceStatistics"/>), so no pixel is read for them; otherwise, and with a NoData
    /// override, they are read from the file.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">A formula that does not exist or that the raster cannot compute.</exception>
    string GetEntryRasterValueInfo(string entryPath, RasterAnalysisOptions? options);

    /// <summary>
    /// Get raster value (temperature/elevation/etc.) at a specific pixel location
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">The pixel is outside the raster.</exception>
    string GetRasterPointValue(string path, int x, int y);

    /// <summary>
    /// <see cref="GetRasterPointValue(string, int, int)"/> with the options of the values (the NoData override, the formula):
    /// the pixel coordinates of an R-JPEG's raw thermal grid (§7.1). Options that libddb cannot apply to pixel
    /// coordinates are refused, never dropped.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">The pixel is outside the raster, or the options cannot be applied.</exception>
    string GetRasterPointValue(string path, int x, int y, RasterAnalysisOptions? options);

    /// <summary>
    /// The raster value at a WGS 84 point: the pixel of the file under it, found by libddb's one geo-to-pixel conversion
    /// (D-021), in the units of the band.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">The point is outside the raster, or its pixel has no value.</exception>
    string GetRasterPointValue(string path, double lon, double lat, RasterAnalysisOptions? options = null);

    /// <summary>
    /// Value statistics of the pixels whose centre is inside a WGS 84 rectangle (<c>minLon, minLat, maxLon, maxLat</c>).
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">No pixel of the rectangle has a value.</exception>
    string GetRasterAreaStats(string path, double minLon, double minLat, double maxLon, double maxLat,
        RasterAnalysisOptions? options = null);

    /// <summary>
    /// Get raster value statistics for a rectangular area: its part inside the raster
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">No pixel of the area has a value: it is outside the raster, or
    /// its pixels are all no data.</exception>
    string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1);

    /// <summary>
    /// <see cref="GetRasterAreaStats(string, int, int, int, int)"/> with the options of the values (the NoData override, the
    /// formula). Options that libddb cannot apply to pixel coordinates are refused, never dropped.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">No pixel of the area has a value, or the options cannot be applied.</exception>
    string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1, RasterAnalysisOptions? options);

    /// <summary>
    /// Sample raster values along a GeoJSON LineString (WGS84)
    /// </summary>
    string GetRasterProfile(string path, string geoJsonLineString, int samples);

    /// <summary><see cref="GetRasterProfile(string, string, int)"/> with the options of the values (the NoData override).</summary>
    string GetRasterProfile(string path, string geoJsonLineString, int samples, RasterAnalysisOptions? options);

    /// <summary>
    /// <see cref="ExportRaster(string, string, string?, string?, string?, string?, string?, string?, int, Action{double, string?}?, CancellationToken)"/>
    /// with a NoData value that replaces the one of the bands (FR-RAS-31).
    /// </summary>
    void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize, double? nodata,
        Action<double, string?>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ExportRaster(string, string, string?, string?, string?, string?, string?, string?, int, double?, Action{double, string?}?, CancellationToken)"/>
    /// with the options of the values: the NoData value, the unit of the rescale and the WGS 84 window
    /// (<see cref="RasterAnalysisOptions.Bbox"/>) to export instead of the whole raster (FR-RAS-16).
    /// </summary>
    void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize, RasterAnalysisOptions? options,
        Action<double, string?>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Mask orthophoto borders making them transparent. An output that exists is replaced only with
    /// <paramref name="overwrite"/>, in one rename once the mask is complete (a failed or cancelled call leaves it as
    /// it was); without it, libddb refuses it.
    /// </summary>
    void MaskBorders(string input, string output, int nearDist = 15, bool white = false, bool overwrite = false);

    /// <summary>
    /// Where the rasters <paramref name="paths"/> would be with the coordinate system <paramref name="crs"/>, or what
    /// coordinate system they have now when it is null (<see cref="IDdbWrapper.PreviewRasterCrs"/>): libddb's JSON,
    /// passed through. With no path and a <paramref name="crs"/> it only checks the text. Writes nothing.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">The text is not a coordinate system a raster can have.</exception>
    /// <exception cref="DdbNotFoundException">A path is not in the index.</exception>
    string PreviewRasterCrs(IReadOnlyList<string> paths, string? crs);

    /// <summary>
    /// The coordinate systems that the rasters <paramref name="paths"/> may have, with their evidence
    /// (<see cref="IDdbWrapper.SuggestRasterCrs"/>): libddb's JSON, passed through.
    /// </summary>
    /// <exception cref="DdbNotFoundException">A path is not in the index.</exception>
    string SuggestRasterCrs(IReadOnlyList<string> paths);

    /// <summary>
    /// Writes the coordinate system <paramref name="crs"/> into the raster at the dataset path <paramref name="path"/>
    /// (<see cref="IDdbWrapper.SetRasterCrs"/>): the file is replaced in one rename, or not written when it has this
    /// coordinate system already. The index is not changed: the caller indexes the file.
    /// </summary>
    /// <exception cref="DdbInvalidArgumentsException">The text is not a coordinate system a raster can have, or the file has no georeference or cannot be placed in it.</exception>
    /// <exception cref="DdbCanceledException">The call was canceled.</exception>
    RasterCrsChange SetRasterCrs(string path, string crs);
}
