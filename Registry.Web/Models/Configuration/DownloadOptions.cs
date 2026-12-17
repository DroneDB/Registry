namespace Registry.Web.Models.Configuration;

/// <summary>Download and export limits (keys of the <c>AppSettings</c> section).</summary>
public sealed class DownloadOptions
{
    public const long DefaultMaxExportSizeBytes = 1073741824; // 1 GiB

    /// <summary>The default of <see cref="MaxWcsCoverageSizePixels"/>: a budget of 8192 x 8192 pixels (67.1 megapixels).</summary>
    public const int DefaultMaxWcsCoverageSizePixels = 8192;

    /// <summary>
    /// The largest side of a region libddb renders (WCS GetCoverage): no coverage is wider or taller, whatever the
    /// budget, and it is the largest <see cref="MaxWcsCoverageSizePixels"/> (a setting above it is clamped to it).
    /// What a render may hold in memory is libddb's own guard, 2 GiB of raster data per request.
    /// </summary>
    public const int WcsCoverageSizePixelsLimit = 32768;

    /// <summary>
    /// Maximum number of concurrent downloads per user (or per IP for anonymous users).
    /// Null = unlimited (feature disabled). Minimum value: 1.
    /// </summary>
    public int? MaxConcurrentDownloadsPerUser { get; set; }

    /// <summary>
    /// When true, anonymous users may not download bulk archives (whole dataset, folders, or
    /// multi-file selections). Single-file downloads remain allowed.
    /// </summary>
    public bool DisableAnonymousBulkDownloads { get; set; }

    /// <summary>
    /// Maximum size in bytes of a GeoTIFF raster export (width × height × bytes per pixel × bands of
    /// the source) and of the LAZ file of a point cloud clip download (<c>pointcloud-clip-export</c>, which libddb
    /// stops writing at this size). Both apply to every caller, signed in or not; a clip saved in the dataset
    /// (<c>pointcloud-clip</c>) is limited by the storage quota only. Null means unlimited. Default: 1 GiB.
    /// </summary>
    public long? MaxExportSizeBytes { get; set; } = DefaultMaxExportSizeBytes;

    /// <summary>
    /// The pixel budget of one WCS GetCoverage (WCS 1.0, 1.1 and 2.0), given as the side of a square: a coverage of
    /// width x height pixels is served when width x height is at most this value squared (8192, the default, is 67.1
    /// megapixels), and neither side is above <see cref="WcsCoverageSizePixelsLimit"/>. A budget rather than a side,
    /// because GDAL reads a coverage in strips of 512 rows of its full width: a raster wider than the side would
    /// otherwise not be readable at all. A request above it is an OGC exception that states the limit, never a smaller
    /// image. The WMS keeps its own limit (<see cref="Registry.Web.Utilities.Ogc.WmsValidator.MaxDim"/>). The budget in
    /// force is <see cref="WcsCoveragePixelBudget"/>.
    /// </summary>
    public int MaxWcsCoverageSizePixels { get; set; } = DefaultMaxWcsCoverageSizePixels;

    /// <summary>
    /// The side of the WCS pixel budget in force: <see cref="MaxWcsCoverageSizePixels"/>, the default when it is not
    /// positive, and <see cref="WcsCoverageSizePixelsLimit"/> when it is above (the start logs that it was clamped).
    /// </summary>
    public int WcsCoverageSizeInForce() => MaxWcsCoverageSizePixels switch
    {
        <= 0 => DefaultMaxWcsCoverageSizePixels,
        > WcsCoverageSizePixelsLimit => WcsCoverageSizePixelsLimit,
        var size => size
    };

    /// <summary>The most pixels, width x height, of one WCS GetCoverage: the square of <see cref="WcsCoverageSizeInForce"/>.</summary>
    public long WcsCoveragePixelBudget()
    {
        long side = WcsCoverageSizeInForce();
        return side * side;
    }
}
