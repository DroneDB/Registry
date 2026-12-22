namespace Registry.Web.Services.HeavyTasks;

/// <summary>
/// Canonical identifiers of the built-in heavy tools, shared by every component that
/// has to recognize a task by its tool rather than by a local string literal.
/// </summary>
public static class HeavyToolIds
{
    /// <summary>Dataset build tool (matches the JobIndex.ToolId default).</summary>
    public const string Build = "build";

    /// <summary>Remote photogrammetry tool.</summary>
    public const string Photogrammetry = "photogrammetry";

    /// <summary>Index rescan tool.</summary>
    public const string RescanIndex = "rescan-index";

    /// <summary>Rescan of selected entries: unlike <see cref="RescanIndex"/> it does not lock the dataset.</summary>
    public const string RescanEntries = "rescan-entries";

    /// <summary>Dataset import tool: <c>ImportManager</c> creates the dataset it fills.</summary>
    public const string ImportDataset = "import-dataset";

    /// <summary>Mask Borders: the masked copy of a georaster (FR-PRC-12, D-013).</summary>
    public const string MaskBorders = "mask-borders";

    /// <summary>Set Coordinate System: the coordinate system of GeoTIFF files, written into the files themselves.</summary>
    public const string SetRasterCrs = "set-raster-crs";
}
