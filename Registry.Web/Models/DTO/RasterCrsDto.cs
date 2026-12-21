namespace Registry.Web.Models.DTO;

/// <summary>
/// Request body for <c>POST raster-crs/preview</c>: the files, and the coordinate system to preview for them.
/// </summary>
public class RasterCrsPreviewRequestDto
{
    /// <summary>The GeoTIFF files (<c>.tif</c>, <c>.tiff</c>, <c>.cog</c>): 1 to 100 dataset paths.</summary>
    public string?[]? Paths { get; set; }

    /// <summary>
    /// An EPSG code (<c>EPSG:2193</c>), WKT or a PROJ string, at most 16384 characters; absent for the coordinate
    /// system the files have now.
    /// </summary>
    public string? Crs { get; set; }
}

/// <summary>
/// Request body for <c>POST raster-crs/suggestions</c>: the files that need a coordinate system.
/// </summary>
public class RasterCrsSuggestionsRequestDto
{
    /// <summary>The GeoTIFF files (<c>.tif</c>, <c>.tiff</c>, <c>.cog</c>): 1 to 100 dataset paths.</summary>
    public string?[]? Paths { get; set; }
}
