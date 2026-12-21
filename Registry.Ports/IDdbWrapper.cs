using System;
using System.Threading;
using System.Collections.Generic;
using System.Text.Json;
using Registry.Ports.DroneDB;

namespace Registry.Ports;

public interface IDdbWrapper
{
    public string GetVersion();
    public string Init(string directory);

    public List<Entry> Add(string ddbPath, string path, bool recursive = false);

    public List<Entry> Add(string ddbPath, string[] paths, bool recursive = false);

    /// <summary>
    /// Adds files in one native call, each with the hash its writer computed (DDBAddWithHints): DroneDB
    /// uses a hint only while the file still has its size and write time, so a stale hint is never
    /// indexed. Paths are absolute; folders are not expanded. With <paramref name="stopOnError"/> false
    /// a file that fails only fails itself.
    /// </summary>
    public BatchAddResult AddWithHints(string ddbPath, IReadOnlyList<AddItem> files, bool stopOnError = false);

    public void Remove(string ddbPath, string path);

    public void Remove(string ddbPath, string[] paths);

    public List<Entry> Info(string path, bool recursive = false, int maxRecursionDepth = 0, bool withHash = false);

    /// <summary>
    /// <c>DDBInfo</c> of files, without the hash and without stopping at a file libddb cannot parse (the check
    /// of the metadata of many photos): such a file is left out of the result, and each entry's
    /// <c>path</c> is "file://" plus the path as given (libddb does not normalize it).
    /// </summary>
    public List<Entry> InfoOfFiles(string[] paths);

    /// <summary>
    /// Closes the idle pooled index connections of the datasets under a folder
    /// (DDBReleaseConnections). Returns how many were closed.
    /// </summary>
    public int ReleaseConnections(string path);

    /// <summary>
    /// Moves the committed changes of the index of a dataset folder from its WAL into the database
    /// file (DDBCheckpoint). False when another connection kept it from completing.
    /// </summary>
    public bool Checkpoint(string ddbPath);

    /// <summary>
    /// Exact lookup of one entry (file or folder), including its metadata.
    /// </summary>
    /// <param name="ddbPath">Dataset folder (parent of .ddb)</param>
    /// <param name="path">Dataset-relative path with forward slashes, no wildcards</param>
    /// <returns>The entry, or null if the index has no entry with this path</returns>
    public Entry? GetEntry(string ddbPath, string path);

    /// <summary>
    /// The entries selected by <paramref name="query"/> (filtered natively), sorted by path,
    /// with properties, geometries and meta.
    /// </summary>
    /// <param name="ddbPath">Dataset folder (parent of .ddb)</param>
    /// <param name="query">Dataset-relative folder with forward slashes, and filters</param>
    public List<Entry> ListEntries(string ddbPath, EntryQuery query);

    /// <summary>
    /// <see cref="ListEntries"/> without properties, geometries and meta: a fraction of the
    /// native work, payload and managed allocations.
    /// </summary>
    public List<EntrySummary> ListEntrySummaries(string ddbPath, EntryQuery query);

    /// <summary>The thumbnail of the file at <paramref name="filePath"/>, <paramref name="size"/> pixels wide.</summary>
    /// <exception cref="DdbInvalidContentException">The file is there but its reader cannot open it (an image
    /// extension on other content): the file's content, not a failure of the server.</exception>
    public byte[] GenerateThumbnail(string filePath, int size);

    public byte[] GenerateMemoryTile(string inputPath, int tz, int tx, int ty, int tileSize, bool tms,
        bool forceRecreate, string inputPathHash, string outputFormat);

    public Stamp GetStamp(string ddbPath);

    /// <summary>
    /// The checksum of the dataset's stamp (<see cref="Stamp.Checksum"/>) without building the
    /// stamp (DDBGetStampChecksum).
    /// </summary>
    public string GetStampChecksum(string ddbPath);

    /// <summary>
    /// Applies <paramref name="delta"/> with the files it adds taken from <paramref name="sourcePath"/>, and returns
    /// the conflicts. For files whose hashes the caller checked against the delta while it received them
    /// (<c>DDBApplyDeltaEx</c>, ABI 2.0): libddb does not read those files again. <paramref name="verifiedHashes"/> maps a delta
    /// path (its exact spelling) to the lowercase hex SHA-256 the delta gives it; every other added file
    /// is hashed by libddb. An entry that is not a file the delta adds, or has another hash, fails the
    /// call (<see cref="DdbInvalidArgumentsException"/>) before anything changes.
    /// </summary>
    public List<string> ApplyDelta(Delta delta, string sourcePath, string ddbPath, MergeStrategy mergeStrategy,
        string? sourceMetaDump, IReadOnlyDictionary<string, string> verifiedHashes);

    public Delta Delta(Stamp source, Stamp target);
    public Dictionary<string, bool> ComputeDeltaLocals(Delta delta, string ddbPath, string hlDestFolder = "");

    public void MoveEntry(string ddbPath, string source, string dest);

    /// <param name="options">Limits of this build (DDBBuildEx); null: none, the plain DDBBuild.</param>
    public void Build(string ddbPath, string? source = null, string? dest = null, bool force = false,
        bool pendingOnly = false, BuildOptions? options = null);

    /// <summary>
    /// <see cref="Build(string, string?, string?, bool, bool, BuildOptions?)"/> that reports its progress (FR-PRC-42):
    /// the fraction done (0..1, or -1 while nothing is measured) and the phase, through <c>DDBBuildEx2</c>.
    /// </summary>
    public void Build(string ddbPath, string? source, string? dest, bool force, bool pendingOnly, BuildOptions? options,
        Action<double, string?>? progress);

    /// <summary>
    /// The build state and the existing artifacts of several entries with one index open
    /// (DDBGetBuildArtifacts): one element per path, in input order. libddb owns the build
    /// layout, the states and the type rules; Registry serves the paths it returns.
    /// </summary>
    /// <param name="ddbPath">Dataset folder (parent of .ddb)</param>
    /// <param name="paths">Dataset-relative entry paths (exact match)</param>
    public EntryBuildArtifacts[] GetBuildArtifacts(string ddbPath, string[] paths);

    /// <summary>
    /// A file of a build, checked by libddb (DDBResolveBuildFile): its absolute path and, for a declared artifact,
    /// the media type of the manifest. It serves <c>.../build/{hash}/{path}</c>, tiles included.
    /// </summary>
    /// <param name="ddbPath">Dataset folder (parent of .ddb)</param>
    /// <param name="hash">The key of the build (<see cref="EntryBuild.BuildKey"/>: the hash, or the hash and the digest of the georeference)</param>
    /// <param name="path">The file, relative to the build root (an artifact path or a file below a directory artifact)</param>
    /// <returns>The file, or null when no build has this hash or the file is not one of its artifacts</returns>
    /// <exception cref="DdbInvalidArgumentsException">The hash is malformed or the path breaks the dataset path rules.</exception>
    public ResolvedBuildFile? ResolveBuildFile(string ddbPath, string hash, string path);

    /// <summary>The entry types of libddb and what it does with them (DDBGetEntryTypes).</summary>
    public IReadOnlyList<EntryTypeInfo> GetEntryTypes();

    /// <summary>
    /// libddb's dataset path rule (DDBNormalizePath): the normalized form of
    /// <paramref name="path"/> or the first rule it breaks. No dataset is opened.
    /// </summary>
    /// <param name="path">A dataset-relative path, '/' or '\' separated. A NUL byte or a lone
    /// surrogate, which the C API cannot receive, is rejected by the adapter itself
    /// (<see cref="NormalizedEntryPath.RejectUnmarshallable"/>).</param>
    /// <param name="reservedFirstSegments">Names reserved as the first segment only (Registry's
    /// ".uploads"); null or empty reserves none. ".ddb" is always reserved, at any depth.</param>
    /// <exception cref="System.ArgumentException">A reserved name is not a single segment.</exception>
    public NormalizedEntryPath NormalizePath(string path, IReadOnlyCollection<string>? reservedFirstSegments = null);

    /// <summary>
    /// Copies the build of an entry (its artifacts and pending marker) to another dataset
    /// (DDBCopyBuildArtifacts), so a copied or moved file needs no rebuild.
    /// </summary>
    /// <exception cref="DdbNotFoundException">No buildable entry of the source has this hash.</exception>
    /// <exception cref="DdbBuildInProgressException">A build of it runs in either dataset (nothing copied).</exception>
    /// <exception cref="DdbRetryableException">The destination's disk is (nearly) full.</exception>
    public CopiedBuildArtifacts CopyBuildArtifacts(string sourceDdbPath, string destinationDdbPath, string hash);

    /// <summary>
    /// Whether the dataset has pending (deferred) builds a retry can progress (DDBIsBuildPending,
    /// deprecated in libddb 2.x): a build that only waits for missing files
    /// (<see cref="PendingBuildInfo.AwaitingFiles"/>) does not count. Kept for the pending-build
    /// scheduling until libddb answers it through DDBBuild pendingOnly: libddb 2.x has no other
    /// dataset-wide pending query.
    /// </summary>
    public bool IsBuildPending(string ddbPath);

    /// <summary>
    /// The pending (deferred) builds of the dataset: builds skipped because a dependency was
    /// missing at the last attempt (DDBGetPendingBuildInfo, deprecated in libddb 2.x).
    /// Read-only. Kept for the same reason as <see cref="IsBuildPending"/>.
    /// </summary>
    public PendingBuildInfo[] GetPendingBuildInfo(string ddbPath);

    /// <summary>
    /// Cleans up a dataset by removing index entries whose underlying files no
    /// longer exist on disk and orphaned build artifacts.
    /// </summary>
    /// <param name="ddbPath">Path to the DroneDB database (parent of ".ddb")</param>
    /// <returns>Lists of removed entry paths and build artifact hashes</returns>
    public DdbCleanupResult Cleanup(string ddbPath);

    /// <summary>
    /// Removes what libddb's cache and the temporary folder kept past the ages of <paramref name="options"/>, by the
    /// last change of each entry (DDBCleanupCache, ABI 2.13): rendered tiles, downloaded copies of remote rasters, DSM
    /// tiles, request folders no request holds, libddb's folders in the temporary folder, and the artefact cache an
    /// earlier libddb kept. Process-wide: no dataset is opened. Stops between entries when
    /// <paramref name="cancellationToken"/> is canceled (<see cref="DdbCanceledException"/>).
    /// </summary>
    /// <param name="options">The ages and the dry run; null for libddb's defaults.</param>
    /// <param name="cancellationToken">Stops the cleanup at its next entry.</param>
    /// <returns>What was removed (or would be, in a dry run), by kind.</returns>
    /// <exception cref="DdbInvalidArgumentsException">An age is outside 0 to <see cref="CacheCleanupOptions.MaxDays"/>.</exception>
    public CacheCleanupResult CleanupCache(CacheCleanupOptions? options, CancellationToken cancellationToken);

    public Meta MetaAdd(string ddbPath, string key, string data, string? path = null);

    public Meta MetaSet(string ddbPath, string key, string data, string? path = null);

    public int MetaRemove(string ddbPath, string id);

    public string? MetaGet(string ddbPath, string key, string? path = null);

    public int MetaUnset(string ddbPath, string key, string? path = null);

    public List<MetaListItem> MetaList(string ddbPath, string? path = null);

    public List<MetaDump> MetaDump(string ddbPath, string? ids = null);

    /// <summary>
    /// The data-only STAC document (<c>DDBStacData</c>): the Item of <paramref name="entry"/>, or the
    /// Collection of the dataset when it is null or empty, without any member made from a URL or an ID ("id",
    /// "collection", "links", asset "href"s), which Registry owns. Keys in libddb's (sorted) order.
    /// </summary>
    /// <exception cref="DdbNotFoundException">No entry has this path.</exception>
    public JsonElement StacData(string ddbPath, string? entry);

    /// <summary>
    /// The data-only STAC ItemCollection (<c>DDBStacItemCollectionData</c>): the entries with a geometry,
    /// in path order, filtered by <paramref name="bbox"/> ("minX,minY,maxX,maxY", EPSG:4326) and
    /// <paramref name="datetime"/> (RFC 3339 instant or interval), paged; <c>numberMatched</c> counts every match.
    /// </summary>
    public JsonElement StacItemCollectionData(string ddbPath, string? bbox, string? datetime, int limit, int offset);

    /// <summary>
    /// Rescans all files in the index to update metadata
    /// </summary>
    /// <param name="ddbPath">Path to the DroneDB database</param>
    /// <param name="options">What to rescan; null rescans every entry and stops on the first error</param>
    /// <returns>List of rescan results for each processed entry</returns>
    public List<RescanResult> RescanIndex(string ddbPath, RescanOptions? options = null);

    /// <summary>
    /// The images of the index whose footprint intersects a geometry, best view first (<c>DDBFindCoverage</c>, ABI 2.10).
    /// </summary>
    /// <param name="ddbPath">Path to the DroneDB database</param>
    /// <param name="geometryGeoJson">A GeoJSON Point, LineString or Polygon in EPSG:4326</param>
    /// <param name="limit">The most images returned, 1 to 100; null for libddb's default (20)</param>
    /// <exception cref="DdbInvalidArgumentsException">The geometry or the limit is not one libddb accepts.</exception>
    public List<CoverageResult> FindCoverage(string ddbPath, string geometryGeoJson, int? limit = null);
    string ThumbnailMimeType { get; }

    /// <summary>
    /// Get raster info including bands, detected sensor, and presets, and <c>indexLayer</c>: the spectral
    /// indices the raster can render as a map layer (<see cref="Registry.Ports.DroneDB.RasterIndexLayer"/>)
    /// </summary>
    public string GetRasterInfo(string path);

    /// <summary>
    /// Get raster statistics and histogram for a band or formula
    /// </summary>
    public string GetRasterMetadata(string path, string? formula = null, string? bandFilter = null);

    /// <summary>
    /// Generate thumbnail with extended visualization params
    /// </summary>
    public byte[] GenerateThumbnailEx(string filePath, int size, string? preset = null,
        string? bands = null, string? formula = null, string? bandFilter = null,
        string? colormap = null, string? rescale = null);

    /// <summary>
    /// Generate thumbnail with extended visualization params and a NoData value that replaces the one of the bands
    /// (FR-RAS-31)
    /// </summary>
    public byte[] GenerateThumbnailEx(string filePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, double? nodata);

    /// <summary>
    /// Generate thumbnail with extended visualization params and the options of the render: the NoData value that replaces
    /// the one of the bands (FR-RAS-31) and the unit of the rescale of a thermal formula
    /// (<see cref="Registry.Ports.DroneDB.RasterAnalysisOptions.RescaleUnit"/>, D-022)
    /// </summary>
    public byte[] GenerateThumbnailEx(string filePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// Generate a tile with extended visualization params and the options of the render (the NoData value and the unit
    /// of the rescale of a thermal formula; null for none), encoded once by libddb in <paramref name="outputFormat"/>
    /// (<c>png</c>, <c>jpeg</c>, <c>webp</c>), so the bytes are served as they come.
    /// </summary>
    public byte[] GenerateMemoryTileEx(string inputPath, int tz, int tx, int ty,
        int tileSize, bool tms, bool forceRecreate, string inputPathHash,
        string? preset, string? bands, string? formula, string? bandFilter, string? colormap, string? rescale,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options, string outputFormat);

    /// <summary>
    /// Validate merge-multispectral inputs
    /// </summary>
    public string ValidateMergeMultispectral(string[] paths);

    /// <summary>
    /// Preview merge-multispectral result
    /// </summary>
    public byte[] PreviewMergeMultispectral(string[] paths, string? previewBands = null, int thumbSize = 512);

    /// <summary>
    /// Merge single-band rasters into a multi-band GeoTIFF. An output that exists is replaced only with
    /// <paramref name="overwrite"/>, in one rename once the merge is complete (a failed call leaves it as it was);
    /// without it, libddb refuses it.
    /// </summary>
    public void MergeMultispectral(string[] paths, string outputCog, bool overwrite = false);

    /// <summary>
    /// Validate that source and reference rasters are compatible for alignment
    /// </summary>
    public string ValidateAlignRaster(string sourcePath, string referencePath);

    /// <summary>
    /// Align a source GeoTIFF to a reference GeoTIFF and write the aligned GeoTIFF. An output that exists is replaced
    /// only with <paramref name="overwrite"/>, in one rename once it is complete (a failed call leaves it as it was);
    /// without it, libddb refuses it.
    /// </summary>
    public string AlignRaster(string sourcePath, string referencePath, string outputPath, string mode = "similarity",
        bool overwrite = false);

    /// <summary>
    /// Export raster with visualization params applied as GeoTIFF
    /// </summary>
    public void ExportRaster(string inputPath, string outputPath,
        string? preset = null, string? bands = null, string? formula = null,
        string? bandFilter = null, string? colormap = null, string? rescale = null);

    /// <summary>
    /// Export raster with visualization params applied as GeoTIFF using the
    /// block-windowed implementation (bounded peak memory), with incremental
    /// progress reporting and cooperative cancellation. Raises
    /// <c>DdbCanceledException</c> when canceled via the token.
    /// </summary>
    public void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale,
        int tileSize, System.Action<double, string?>? progress,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Writes the training data of the ODM project in the dataset folder <paramref name="folder"/> to
    /// <paramref name="outFolder"/> (DDBExportSplatTrainingData): a COLMAP sparse model, the images and
    /// the georeference of the project. Reports the fraction done and the phase; a canceled call raises
    /// <c>DdbCanceledException</c>.
    /// </summary>
    public SplatTrainingExport ExportSplatTrainingData(string ddbPath, string folder, string outFolder,
        SplatTrainingOptions? options, System.Action<double, string?>? progress,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Writes the exact statistics of the COG of the built GeoRaster <paramref name="entryPath"/> next to it when it
    /// has none (DDBBuildRasterStatistics), on at most <see cref="BuildOptions.Threads"/> threads. Raises
    /// <c>DdbBuildInProgressException</c> while a build of the entry runs.
    /// </summary>
    public RasterStatisticsStatus BuildRasterStatistics(string ddbPath, string entryPath, BuildOptions? options,
        System.Action<double, string?>? progress, System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Makes the <c>.spz</c> of the splat <paramref name="entryPath"/> in the build folder of the entry, or
    /// returns the file that is there (DDBExportSplatSpz). Raises <c>DdbBuildInProgressException</c> while a build
    /// or another export of the entry holds its build lock.
    /// </summary>
    public SplatSpzExport ExportSplatSpz(string ddbPath, string entryPath,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Writes the points of the built point cloud <paramref name="entryPath"/> that the clip volumes select to the LAZ file
    /// <paramref name="outputPath"/> (DDBClipPointCloud). Reports the fraction of the points read and the phase; a canceled
    /// call raises <c>DdbCanceledException</c>, a clip file larger than <see cref="PointCloudClipOptions.MaxBytes"/>
    /// raises <c>DdbInvalidArgumentsException</c> with the reason <c>outputTooLarge</c>. A failed or canceled call leaves no file.
    /// </summary>
    public PointCloudClipResult ClipPointCloud(string ddbPath, string entryPath, string outputPath,
        PointCloudClipOptions options, System.Action<double, string?>? progress,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Get raster value info (min/max/unit/dimensions), including thermal calibration if applicable
    /// </summary>
    public string GetRasterValueInfo(string path);

    /// <summary>
    /// Get raster value info with the options of the values
    /// </summary>
    public string GetRasterValueInfo(string path, Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// <see cref="GetRasterValueInfo(string, Registry.Ports.DroneDB.RasterAnalysisOptions?)"/> of the file of the entry
    /// <paramref name="entryPath"/> of the dataset <paramref name="ddbPath"/> (DDBGetRasterValueInfoEx2), with the same
    /// output: the exact statistics of a GeoRaster are those its COG build counted in the uploaded file when the build
    /// kept them (<see cref="Registry.Ports.DroneDB.BuildArtifact.SourceStatistics"/>), so no pixel is read for them.
    /// Raises <c>DdbNotFoundException</c> for an entry that is not in the dataset.
    /// </summary>
    public string GetEntryRasterValueInfo(string ddbPath, string entryPath,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// Get raster value (temperature/elevation/etc.) at a specific pixel location
    /// </summary>
    public string GetRasterPointValue(string path, int x, int y);

    /// <summary>
    /// Get the raster value at a pixel with the options of the values; options that cannot be applied to pixel
    /// coordinates are refused (<see cref="Registry.Ports.DroneDB.DdbInvalidArgumentsException"/>), never dropped
    /// </summary>
    public string GetRasterPointValue(string path, int x, int y, Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// Get the raster value at a WGS 84 point (the pixel of the file under it)
    /// </summary>
    public string GetRasterPointValue(string path, double lon, double lat,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options = null);

    /// <summary>
    /// Get value statistics of the pixels whose centre is inside a WGS 84 rectangle
    /// </summary>
    public string GetRasterAreaStats(string path, double minLon, double minLat, double maxLon, double maxLat,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options = null);

    /// <summary>
    /// Get raster value statistics for a rectangular area
    /// </summary>
    public string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1);

    /// <summary>
    /// Get raster value statistics for a rectangular area with the options of the values; options that cannot be applied
    /// to pixel coordinates are refused (<see cref="Registry.Ports.DroneDB.DdbInvalidArgumentsException"/>), never dropped
    /// </summary>
    public string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// Sample raster values along a GeoJSON LineString (WGS84). Returns a JSON
    /// profile with equispaced samples suitable for elevation/temperature charts.
    /// </summary>
    /// <param name="path">Path to the raster</param>
    /// <param name="geoJsonLineString">GeoJSON LineString geometry (WGS84)</param>
    /// <param name="samples">Requested number of equispaced samples (clamped 2..4096)</param>
    public string GetRasterProfile(string path, string geoJsonLineString, int samples);

    /// <summary>
    /// <see cref="GetRasterProfile(string, string, int)"/> with the options of the values (the NoData override)
    /// </summary>
    public string GetRasterProfile(string path, string geoJsonLineString, int samples,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// Export a raster with visualization params and a NoData value that replaces the one of the bands (FR-RAS-31)
    /// </summary>
    public void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize, double? nodata,
        System.Action<double, string?>? progress,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ExportRaster(string, string, string?, string?, string?, string?, string?, string?, int, double?, System.Action{double, string?}?, System.Threading.CancellationToken)"/>
    /// with the options of the values: the NoData value, the unit of the rescale and the WGS 84 window
    /// (<see cref="Registry.Ports.DroneDB.RasterAnalysisOptions.Bbox"/>) to export instead of the whole raster (FR-RAS-16).
    /// </summary>
    public void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options,
        System.Action<double, string?>? progress,
        System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Calculate stockpile volume (cut/fill/net) over a polygon on a DEM raster.
    /// </summary>
    /// <param name="path">Path to the elevation raster</param>
    /// <param name="polygonGeoJson">GeoJSON Polygon or MultiPolygon (WGS84)</param>
    /// <param name="baseMethod">One of lowest_perimeter, average_perimeter, best_fit, flat</param>
    /// <param name="flatElevation">Elevation used when baseMethod = flat</param>
    public string CalculateVolume(string path, string polygonGeoJson, string baseMethod, double flatElevation);

    /// <summary>
    /// Auto-detect a stockpile footprint starting from a click on the raster.
    /// </summary>
    /// <param name="path">Path to the elevation raster</param>
    /// <param name="lat">Click latitude (WGS84)</param>
    /// <param name="lon">Click longitude (WGS84)</param>
    /// <param name="radiusMeters">Search radius (meters)</param>
    /// <param name="sensitivity">Detail level in [0,1]</param>
    public string DetectStockpile(string path, double lat, double lon, double radiusMeters, float sensitivity);

    /// <summary>
    /// Auto-detect ALL stockpile footprints by full-DEM scan.
    /// </summary>
    /// <param name="path">Path to the elevation raster</param>
    /// <param name="sensitivity">Detail level in [0,1]</param>
    /// <param name="minAreaM2">Minimum component area in square meters (>=0)</param>
    /// <param name="maxResults">Maximum number of stockpiles to return (capped at 500)</param>
    public string DetectAllStockpiles(string path, float sensitivity, double minAreaM2, int maxResults);

    /// <summary>
    /// Generate contour lines from a single-band elevation raster (DEM/DSM/DTM).
    /// Returns a GeoJSON FeatureCollection of LineString features with an `elev` property (WGS84).
    /// Either <paramref name="interval"/> or <paramref name="count"/> must be provided.
    /// </summary>
    /// <param name="path">Path to the raster</param>
    /// <param name="interval">Vertical interval between contour levels (raster units). Null to derive from <paramref name="count"/>.</param>
    /// <param name="count">Target number of contour levels. Null when <paramref name="interval"/> is set.</param>
    /// <param name="baseOffset">Reference base elevation for level alignment</param>
    /// <param name="minElev">Drop contours below this elevation; null disables the bound</param>
    /// <param name="maxElev">Drop contours above this elevation; null disables the bound</param>
    /// <param name="simplifyTolerance">Geometry simplification tolerance in raster CRS units (0 = none)</param>
    /// <param name="bandIndex">1-based raster band index</param>
    public string GenerateContours(string path,
                                   double? interval,
                                   int? count,
                                   double baseOffset = 0.0,
                                   double? minElev = null,
                                   double? maxElev = null,
                                   double simplifyTolerance = 0.0,
                                   int bandIndex = 1);

    /// <summary>
    /// <see cref="GenerateContours(string, double?, int?, double, double?, double?, double, int)"/> with the options of the
    /// values (the NoData override)
    /// </summary>
    public string GenerateContours(string path, double? interval, int? count, double baseOffset, double? minElev,
        double? maxElev, double simplifyTolerance, int bandIndex,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options);

    /// <summary>
    /// <see cref="GenerateContours(string, double?, int?, double, double?, double?, double, int, Registry.Ports.DroneDB.RasterAnalysisOptions?)"/>
    /// with progress (fraction 0..1, phase) and a cancel token (<c>DDBGenerateContoursEx2</c>). The output has
    /// <c>truncated</c> and <c>featureCap</c>.
    /// </summary>
    public string GenerateContours(string path, double? interval, int? count, double baseOffset, double? minElev,
        double? maxElev, double simplifyTolerance, int bandIndex,
        Registry.Ports.DroneDB.RasterAnalysisOptions? options, Action<double, string?>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Mask orthophoto borders making them transparent. An output that exists is replaced only with
    /// <paramref name="overwrite"/>, in one rename once the mask is complete (a failed or cancelled call leaves it as
    /// it was); without it, libddb refuses it.
    /// </summary>
    public void MaskBorders(string input, string output, int nearDist = 15, bool white = false, bool overwrite = false);

    // =====================================================================
    // OGC services support (raster region rendering + vector query/describe).
    // =====================================================================

    /// <summary>
    /// Render a geographic region of a georeferenced raster to a compressed
    /// image buffer (PNG / JPEG / WebP). Used by WMS GetMap and WMTS.
    /// </summary>
    /// <param name="inputPath">Path to the source raster.</param>
    /// <param name="bbox">[minX, minY, maxX, maxY] in <paramref name="bboxSrs"/>.</param>
    /// <param name="bboxSrs">CRS authority code (e.g. "EPSG:4326"). Empty/null defaults to EPSG:4326.</param>
    /// <param name="width">Output width in pixels (1..8192).</param>
    /// <param name="height">Output height in pixels (1..8192). What the render warps into memory, width x height x
    /// the bands of the warp (the bands asked for, else the data bands, and the alpha band) x the bytes of a sample of
    /// the raster, is at most 2 GiB: a larger request is refused before the warp with
    /// <see cref="DdbInvalidArgumentsException"/> naming the size asked and the limit.</param>
    /// <param name="format">MIME type ("image/png", "image/jpeg", "image/webp")
    /// or shortcut ("png"/"jpeg"/"webp").</param>
    /// <param name="bands">Optional 1-based band selection (WCS RangeSubset).
    /// When provided the output retains exactly these bands in the requested
    /// order and no alpha channel is appended.</param>
    /// <param name="outputCrs">Optional target CRS authority code (WCS OutputCRS).
    /// Null/empty means "same as <paramref name="bboxSrs"/>" (legacy behaviour).</param>
    /// <param name="background">Optional opaque colour (0xRRGGBB) the image is composited over, with the rounding of
    /// Skia's 8-bit compositing: the image has no transparent pixel (PNG and WebP without alpha, a JPEG with that
    /// colour instead of white where the raster has no data). Null: the transparency of the render. Not for a
    /// GeoTIFF.</param>
    /// <returns>Encoded image bytes.</returns>
    public byte[] RenderRasterRegion(string inputPath, double[] bbox, string bboxSrs,
                                     int width, int height, string format,
                                     int[]? bands = null, string? outputCrs = null, uint? background = null);

    /// <summary>
    /// Render a spectral index (NDVI / NDRE / NDWI / EVI / SAVI) over a raster
    /// region and apply a red-yellow-green color ramp. Used by WMS STYLES.
    /// </summary>
    /// <param name="inputPath">Path to the multi-band source raster.</param>
    /// <param name="indexName">One of NDVI / NDRE / NDWI / SAVI / EVI (case-insensitive), as listed by the raster's
    /// <c>indexLayer</c> (<see cref="GetRasterInfo"/>): libddb refuses the others.</param>
    /// <param name="bbox">[minX, minY, maxX, maxY] in <paramref name="bboxSrs"/>.</param>
    /// <param name="bboxSrs">CRS authority code; null/empty defaults to "EPSG:4326".</param>
    /// <param name="width">Output width (1..8192).</param>
    /// <param name="height">Output height (1..8192). What the render warps into memory, width x height x the bands
    /// the formula reads and the alpha band x 4 bytes (Float32), is at most 2 GiB: a larger request is refused before
    /// the warp with <see cref="DdbInvalidArgumentsException"/> naming the size asked and the limit.</param>
    /// <param name="format">MIME type or shortcut ("image/png" / "png" / etc.).</param>
    /// <param name="background">Optional opaque colour (0xRRGGBB) under the image, as for
    /// <see cref="RenderRasterRegion"/>.</param>
    public byte[] RenderRasterIndex(string inputPath, string indexName, double[] bbox,
                                    string bboxSrs, int width, int height, string format, uint? background = null);

    /// <summary>
    /// The pixels of <see cref="RenderRasterRegion"/> (the natural render, every band of the raster as the map shows
    /// it) instead of an encoded image: RGBA, 8 bits a channel, <paramref name="width"/> x <paramref name="height"/>
    /// x 4 bytes, rows top to bottom, straight (not premultiplied) alpha, what the PNG of the same render decodes to.
    /// For a host that composites several renders: no encode and decode per render. The pixels are valid while
    /// <paramref name="read"/> runs only (they are libddb's).
    /// </summary>
    public void RenderRasterRegionPixels(string inputPath, double[] bbox, string bboxSrs, int width, int height,
                                         RasterPixelsReader read);

    /// <summary>The pixels of <see cref="RenderRasterIndex"/>, as <see cref="RenderRasterRegionPixels"/> gives them.</summary>
    public void RenderRasterIndexPixels(string inputPath, string indexName, double[] bbox, string bboxSrs, int width,
                                        int height, RasterPixelsReader read);

    /// <summary>
    /// Sample a georeferenced raster at a geographic point (WMS GetFeatureInfo /
    /// OGC API Coverages point access).
    /// </summary>
    /// <param name="inputPath">Path to the source raster.</param>
    /// <param name="x">X coordinate in <paramref name="srs"/>.</param>
    /// <param name="y">Y coordinate in <paramref name="srs"/>.</param>
    /// <param name="srs">CRS authority code (defaults to "EPSG:4326").</param>
    /// <returns>JSON string with bands, pixel, lon and lat fields.</returns>
    public string QueryRasterPoint(string inputPath, double x, double y, string? srs = null);

    /// <summary>
    /// Query features from a vector dataset (WFS GetFeature / OGC API Items).
    /// </summary>
    /// <param name="vectorPath">Path to the vector source (typically vec/source.gpkg).</param>
    /// <param name="query">Layer, filters, paging and output format.</param>
    /// <returns>Encoded features as a string.</returns>
    public string QueryVector(string vectorPath, VectorQuery query);

    /// <summary>
    /// Number of features of <paramref name="query"/>'s layer that match its bbox and feature ids
    /// (paging and format are ignored): WFS numberMatched. A GeoPackage counts with its R-tree
    /// and primary key, without reading features.
    /// </summary>
    public long CountVector(string vectorPath, VectorQuery query);

    /// <summary>
    /// Describe a vector dataset (WFS DescribeFeatureType / OGC API collection).
    /// </summary>
    /// <param name="vectorPath">Path to the vector source.</param>
    /// <param name="layerName">Layer to describe; null = all layers.</param>
    /// <returns>JSON describing driver, layers, fields, geometryType, srs, extent and feature count.</returns>
    public string DescribeVector(string vectorPath, string? layerName = null);

    /// <summary>
    /// Content of a .prj that gives a CAD drawing the coordinate system <paramref name="crs"/>
    /// (DDBMakeCadPrj): ESRI WKT for an authority code, WKT or PROJ string; LOCAL_CS for "local".
    /// </summary>
    /// <exception cref="System.ArgumentException"><paramref name="crs"/> is not a coordinate system.</exception>
    public string MakeCadPrj(string crs);

    /// <summary>
    /// Where the rasters <paramref name="paths"/> of the dataset would be with the coordinate system
    /// <paramref name="crs"/> (<c>DDBPreviewRasterCrs</c>, ABI 2.21), or only what coordinate system they have now when
    /// <paramref name="crs"/> is null: one JSON document, <c>{"requested": ..., "files": [...]}</c>, passed through. With no
    /// path and a <paramref name="crs"/> it only checks the text and answers <c>{"requested": ..., "files": []}</c>. It
    /// writes nothing; a file that cannot be placed is a <c>placeable: false</c> answer, not an error. Cancellable.
    /// </summary>
    /// <param name="ddbPath">Path to the DroneDB database</param>
    /// <param name="paths">Dataset paths of the rasters: at most 100</param>
    /// <param name="crs">An EPSG code, WKT or PROJ text, or null for the current coordinate system only</param>
    /// <exception cref="DdbInvalidArgumentsException">The text is not a coordinate system a raster can have, or the number of paths is not allowed.</exception>
    /// <exception cref="DdbNotFoundException">A path is not in the index.</exception>
    public string PreviewRasterCrs(string ddbPath, string[] paths, string? crs);

    /// <summary>
    /// The coordinate systems that the rasters <paramref name="paths"/> may have, each with its evidence
    /// (<c>DDBSuggestRasterCrs</c>, ABI 2.21): one JSON document, <c>{"files": [...]}</c>, passed through. Reads only the
    /// index of this dataset. Cancellable.
    /// </summary>
    /// <param name="ddbPath">Path to the DroneDB database</param>
    /// <param name="paths">Dataset paths of the rasters: at most 100</param>
    /// <exception cref="DdbInvalidArgumentsException">The number of paths is not allowed.</exception>
    /// <exception cref="DdbNotFoundException">A path is not in the index.</exception>
    public string SuggestRasterCrs(string ddbPath, string[] paths);

    /// <summary>
    /// Writes the coordinate system <paramref name="crs"/> into the GeoTIFF file <paramref name="path"/>
    /// (<c>DDBSetRasterCrs</c>, ABI 2.21): the file is replaced by a copy that only has another coordinate system, or
    /// not written at all when it has this one already. Cancellable: a canceled call leaves the file as it was.
    /// </summary>
    /// <param name="path">The full path of the file</param>
    /// <param name="crs">An EPSG code, WKT or PROJ text</param>
    /// <exception cref="DdbInvalidArgumentsException">The text is not a coordinate system a raster can have, or the file has no georeference or cannot be placed in it.</exception>
    /// <exception cref="DdbCanceledException">The call was canceled.</exception>
    public RasterCrsChange SetRasterCrs(string path, string crs);
}
