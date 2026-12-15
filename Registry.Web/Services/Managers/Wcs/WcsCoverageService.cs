using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Registry.Ports.Json;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Ogc;

namespace Registry.Web.Services.Managers.Wcs;

/// <summary>
/// Shared domain operations used by every <see cref="IWcsProtocolHandler"/>.
/// Inherits <see cref="OgcManagerBase"/> only to reuse <c>ResolveAsync</c>,
/// <c>ResolveRasterArtifact</c>, <c>GetServiceUrl</c> and the cache; nothing
/// version-specific lives here.
/// </summary>
public class WcsCoverageService : OgcManagerBase
{
    private readonly ILogger<WcsCoverageService> _logger;
    private readonly INativeWorkGate _gate;
    private readonly RasterInfoCache _rasterInfo;
    private readonly DownloadOptions _downloads;

    /// <summary>The size of a side of the grid DescribeCoverage writes for a raster whose size could not be read.</summary>
    internal const int FallbackGridSize = 1024;

    /// <summary>The parameter that names a coverage in WCS 2.0 (WCS 1.0 says COVERAGE, WCS 1.1 Identifier).</summary>
    public const string CoverageIdParameter = "CoverageId";

    public WcsCoverageService(OgcManagerDependencies dependencies, RasterInfoCache rasterInfo,
        IOptions<DownloadOptions> downloads, ILogger<WcsCoverageService> logger, INativeWorkGate? gate = null)
        : base(dependencies)
    {
        ArgumentNullException.ThrowIfNull(downloads);
        _logger = logger;
        _rasterInfo = rasterInfo;
        _gate = gate ?? Services.Adapters.NativeWorkGate.Default;
        _downloads = downloads.Value;
    }

    /// <summary>
    /// The side of the pixel budget of a GetCoverage, for every WCS version
    /// (<see cref="DownloadOptions.WcsCoverageSizeInForce"/>): the setting, the default when it is not positive,
    /// and never more than the side libddb renders. The budget is its square (<see cref="MaxCoveragePixels"/>).
    /// </summary>
    public int MaxCoverageSizePixels => _downloads.WcsCoverageSizeInForce();

    /// <summary>The most pixels, width x height, of one GetCoverage output (<see cref="DownloadOptions.WcsCoveragePixelBudget"/>).</summary>
    public long MaxCoveragePixels => _downloads.WcsCoveragePixelBudget();

    /// <summary>
    /// The native grid of a coverage whose WGS 84 extent is <paramref name="coverageBbox"/>: the size of the raster
    /// (a square of <see cref="FallbackGridSize"/> pixels when it could not be read) and the size of one pixel. The one
    /// place that decides it: DescribeCoverage of WCS 1.0, 1.1 and 2.0 and GetCoverage use it, so they agree.
    /// </summary>
    public static WcsGrid NativeGrid(WcsRasterInfo info, double[] coverageBbox)
    {
        var width = info.Width > 0 ? info.Width : FallbackGridSize;
        var height = info.Height > 0 ? info.Height : FallbackGridSize;
        return new WcsGrid(width, height, (coverageBbox[2] - coverageBbox[0]) / width,
            (coverageBbox[3] - coverageBbox[1]) / height);
    }

    /// <summary>
    /// Refuses an output of more than <see cref="MaxCoveragePixels"/> pixels, or wider or taller than the side libddb
    /// renders (<see cref="DownloadOptions.WcsCoverageSizePixelsLimit"/>): an OGC exception that states the limit, never
    /// a smaller image than the one asked for. A strip of the full width of a wide raster (GDAL reads 512 rows at a
    /// time) is within the budget; what the render holds in memory is libddb's own guard (<see cref="WcsRenderRefusal"/>).
    /// </summary>
    /// <param name="width">The width of the output, in pixels.</param>
    /// <param name="height">The height of the output, in pixels.</param>
    /// <param name="sizeParameters">The parameters of the request that set the size, the locators of the refusal: the
    /// one of the side above the limit, the width's when both are, or the one of the pixels above the budget. None: the
    /// request names no parameter for the size (<see cref="WcsSizeParameters.Unnamed"/>).</param>
    /// <exception cref="OgcException">The output is above the pixel budget or a side above what libddb renders.</exception>
    public void EnsureWithinLimit(int width, int height, WcsSizeParameters? sizeParameters = null)
    {
        const string askLess = "Ask for a subset or a smaller size (SCALESIZE, SCALEFACTOR, WIDTH, HEIGHT).";
        const int side = DownloadOptions.WcsCoverageSizePixelsLimit;
        var parameters = sizeParameters ?? WcsSizeParameters.Unnamed;
        if (width > side || height > side)
            throw new OgcException("InvalidParameterValue", string.Create(CultureInfo.InvariantCulture,
                $"The coverage would be {width} x {height} pixels, above the WCS limit of {side} pixels a side. {askLess}"),
                400, width > side ? parameters.Width : parameters.Height);

        // Exact counts, the budget with its side: a size one pixel above the limit does not read as the limit itself
        var budget = MaxCoveragePixels;
        var pixels = (long)width * height;
        if (pixels > budget)
            throw new OgcException("InvalidParameterValue", string.Create(CultureInfo.InvariantCulture,
                $"The coverage would be {width} x {height} pixels ({pixels:N0}), above the WCS limit of {budget:N0} pixels " +
                $"({MaxCoverageSizePixels} x {MaxCoverageSizePixels}) per request. {askLess}"), 400, parameters.Pixels);
    }

    /// <summary>List all raster coverages exposed by the dataset (already filtered to
    /// <see cref="Registry.Ports.DroneDB.EntryType.GeoRaster"/> with a valid WGS84 bbox).</summary>
    public async Task<(IDDB Ddb, IReadOnlyList<OgcLayerDto> Layers)> GetCoveragesAsync(
        string orgSlug, string dsSlug, string? folderPath, CancellationToken ct = default)
    {
        var (_, ddb) = await ResolveAsync(orgSlug, dsSlug, ct);
        return (ddb, await CoverageLayersAsync(orgSlug, dsSlug, folderPath, ct));
    }

    // The coverages of GetCoveragesAsync: the built rasters with a WGS84 box
    private async Task<IReadOnlyList<OgcLayerDto>> CoverageLayersAsync(string orgSlug, string dsSlug, string? folderPath,
        CancellationToken ct) =>
        (await LayerCatalog.GetLayersAsync(orgSlug, dsSlug, folderPath, ct: ct))
        .Where(l => l.EntryType == EntryType.GeoRaster && l.HasBuiltArtifact && l.BboxWgs84 != null)
        .ToList();

    /// <summary>
    /// The capabilities document of a WCS version (<paramref name="kind"/>), cached for every reader of the dataset:
    /// <paramref name="write"/> writes it from the coverages, listed by the service of the record cache's own scope, and
    /// the base URL of this request (<see cref="OgcManagerBase"/>'s capabilities rules). <paramref name="write"/>
    /// captures plain values only.
    /// </summary>
    public Task<string> CapabilitiesDocumentAsync(string orgSlug, string dsSlug, string? folderPath, string kind,
        Func<IReadOnlyList<OgcLayerDto>, string, Task<string>> write, CancellationToken ct = default) =>
        CapabilitiesAsync<WcsCoverageService>(orgSlug, dsSlug, kind, folderPath,
            async (wcs, _, root, token) => await write(await wcs.CoverageLayersAsync(orgSlug, dsSlug, folderPath, token),
                ServiceUrl(root, orgSlug, dsSlug, "wcs", folderPath)), ct);

    /// <summary>Resolve a single coverage by id. Throws <see cref="Registry.Web.Exceptions.OgcException"/>
    /// with code <c>NoSuchCoverage</c> when the id is unknown.</summary>
    /// <param name="parameter">The parameter that names the coverage in the version of the request (COVERAGE in WCS 1.0,
    /// Identifier in 1.1, CoverageId in 2.0): the locator of every refusal about it.</param>
    public async Task<(IDDB Ddb, OgcLayerDto Layer)> ResolveCoverageAsync(
        string orgSlug, string dsSlug, string coverageId, string parameter = CoverageIdParameter,
        CancellationToken ct = default)
    {
        var name = Uri.UnescapeDataString(coverageId);
        var (_, ddb) = await ResolveAsync(orgSlug, dsSlug, ct);
        var layer = await LayerCatalog.ResolveAsync(orgSlug, dsSlug, name, ct: ct)
                    ?? throw new OgcException("NoSuchCoverage",
                        $"Coverage '{coverageId}' not found", 404, parameter);
        if (layer.EntryType != EntryType.GeoRaster)
            throw new OgcException("InvalidParameterValue",
                "WCS supports only raster coverages", 400, parameter);
        RequireBuiltRaster(layer, parameter);
        return (ddb, layer);
    }

    /// <summary>Resolve multiple coverages at once. Missing ids are reported in one go.</summary>
    /// <param name="parameter">The parameter that names the coverages (<see cref="ResolveCoverageAsync"/>).</param>
    public async Task<(IDDB Ddb, IReadOnlyList<(string Id, OgcLayerDto Layer)> Coverages)> ResolveCoveragesAsync(
        string orgSlug, string dsSlug, IEnumerable<string> coverageIds, string parameter = CoverageIdParameter,
        CancellationToken ct = default)
    {
        var ids = coverageIds
            .Select(s => Uri.UnescapeDataString(s ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .ToArray();
        if (ids.Length == 0)
            throw new OgcException("MissingParameterValue", $"{parameter} is required", 400, parameter);

        var (_, ddb) = await ResolveAsync(orgSlug, dsSlug, ct);
        var resolved = new List<(string Id, OgcLayerDto Layer)>(ids.Length);
        var missing = new List<string>();
        foreach (var id in ids)
        {
            var layer = await LayerCatalog.ResolveAsync(orgSlug, dsSlug, id, ct: ct);
            if (layer == null) missing.Add(id);
            else
            {
                RequireBuiltRaster(layer, parameter);
                resolved.Add((id, layer));
            }
        }

        if (missing.Count > 0)
            throw new OgcException("NoSuchCoverage",
                $"Coverage{(missing.Count > 1 ? "s" : "")} '{string.Join(",", missing)}' not found",
                404, parameter);
        return (ddb, resolved);
    }

    /// <summary>Probe raster width/height/band metadata for a coverage, cached per raster content
    /// (entry hash). Failures are caught and reported as zeros so callers can fall back to
    /// defaults (and are not cached). GetCoverage uses it: the render that follows fails by itself
    /// when the raster cannot be read. A description must not guess, see <see cref="DescribeRasterAsync"/>.</summary>
    public async Task<WcsRasterInfo> ProbeRasterAsync(IDDB ddb, OgcLayerDto layer, CancellationToken ct = default)
    {
        try
        {
            return await ReadRasterAsync(ddb, layer, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "WCS: probing raster info failed");
            return WcsRasterInfo.Empty;
        }
    }

    /// <summary>
    /// What DescribeCoverage tells of a coverage: its size and its bands (<see cref="WcsCoverageBands"/>), which
    /// GetCoverage must then return. A raster that cannot be read, or whose read does not say what its bands are, is
    /// not described with a size and a band list made up (the 1024-pixel square and the bands of the catalog):
    /// GetCoverage would contradict them, and a client counts the bands it was told. The exception is the one
    /// GetCoverage raises for the same raster: what libddb raised, or 503 when the read has no band list.
    /// </summary>
    /// <exception cref="OgcException">The raster read has no size or no band list (503).</exception>
    public async Task<WcsRasterInfo> DescribeRasterAsync(IDDB ddb, OgcLayerDto layer, CancellationToken ct = default)
    {
        var info = await ReadRasterAsync(ddb, layer, ct);
        if (!WcsCoverageBands.IsDescribed(info))
            throw new OgcException("NoApplicableCode",
                $"The bands of coverage '{layer.Name}' cannot be read from its raster, so it cannot be described", 503);
        return info;
    }

    // The read of the build COG is the one WMS shares
    private async Task<WcsRasterInfo> ReadRasterAsync(IDDB ddb, OgcLayerDto layer, CancellationToken ct) =>
        ParseRasterInfo(await _rasterInfo.GetAsync(layer.EntryHash, ResolveRasterSource(ddb, layer), ct));

    private static WcsRasterInfo ParseRasterInfo(string info)
    {
        if (string.IsNullOrEmpty(info)) return WcsRasterInfo.Empty;
        using var document = JsonDocument.Parse(info);
        var j = document.RootElement;
        var width = Int(j, "width");
        var height = Int(j, "height");
        var bandCount = Int(j, "bandCount");
        var nativeCrs = j.Member("crs").Text() ?? string.Empty;
        var bandNames = new List<string>();
        var colorInterpretations = new List<string>();

        if (j.Member("bands") is not { ValueKind: JsonValueKind.Array } ba)
            return new WcsRasterInfo(width, height, bandCount, bandNames, nativeCrs, colorInterpretations);

        foreach (var b in ba.Items())
        {
            bandNames.Add(b.Member("name").Text() ?? FormattableString.Invariant($"band{bandNames.Count + 1}"));
            // What the band is, whatever the name a sensor profile gives it ("Alpha" for the alpha band)
            colorInterpretations.Add(b.Member("colorInterpretation").Text() ?? string.Empty);
        }
        return new WcsRasterInfo(width, height, bandCount, bandNames, nativeCrs, colorInterpretations);
    }

    private static int Int(JsonElement parent, string name) =>
        parent.Member(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : 0;

    /// <summary>Render the requested region of a coverage to the chosen MIME format.</summary>
    /// <param name="ddb">Resolved DDB handle for the dataset.</param>
    /// <param name="layer">Resolved coverage.</param>
    /// <param name="bbox">[minEast, minNorth, maxEast, maxNorth] in <paramref name="bboxCrs"/>: longitude and latitude
    /// for WGS 84, whatever order the request wrote them in.</param>
    /// <param name="width">Target pixel width. Pass 0 for the native one: the bbox span over the pixel size of the coverage.</param>
    /// <param name="height">Target pixel height. Pass 0 for the native one.</param>
    /// <param name="mime">Output MIME type (e.g. image/tiff, image/png, image/jpeg).</param>
    /// <param name="bands">Optional 1-based band selection (WCS 2.0 RangeSubset /
    /// WCS 1.1 RangeSubset / WCS 1.0 BANDS extension). When non-null the output
    /// preserves exactly these bands in the requested order.</param>
    /// <param name="outputCrs">Optional CRS of the output (WCS 2.0 OUTPUTCRS / WCS 1.0 RESPONSE_CRS,
    /// <see cref="OgcCrs.ParseOutput"/>). Null = the CRS of the bbox.</param>
    /// <param name="bboxCrs">The CRS of <paramref name="bbox"/>; null for WGS 84.</param>
    /// <param name="sizeParameters">The parameters of the request that set the size, the locators of a refusal for its
    /// size (<see cref="EnsureWithinLimit"/>); none when the request names no parameter for it.</param>
    /// <param name="ct">Cancels waiting for a native render slot (not a running render).</param>
    /// <exception cref="OgcException">The bbox is invalid, the output is above <see cref="MaxCoveragePixels"/>, or
    /// libddb refuses the render (<see cref="WcsRenderRefusal"/>).</exception>
    public async Task<byte[]> RenderRegionAsync(IDDB ddb, OgcLayerDto layer, double[] bbox,
        int width, int height, string mime,
        int[]? bands = null, OgcOutputCrs? outputCrs = null, OgcCrs? bboxCrs = null,
        WcsSizeParameters? sizeParameters = null, CancellationToken ct = default)
    {
        if (bbox == null || bbox.Length < 4)
            throw new OgcException("InvalidParameterValue", "Invalid bbox", 400);
        var crs = bboxCrs ?? OgcCrs.Crs84;
        // An axis the client gave no size for gets the native one: the span of the region over the pixel size
        // of the coverage. Whatever the size, it is checked against the limit, never clamped
        if (width <= 0 || height <= 0)
        {
            var info = await ProbeRasterAsync(ddb, layer, ct);
            var bboxWgs84 = crs.Project(bbox, OgcCrs.Crs84);
            var (nativeWidth, nativeHeight) = NativeGrid(info, layer.BboxWgs84 ?? bboxWgs84).SizeOf(bboxWgs84);
            if (width <= 0) width = nativeWidth;
            if (height <= 0) height = nativeHeight;
        }

        EnsureWithinLimit(width, height, sizeParameters);
        var src = ResolveRasterArtifact(ddb, layer);
        var mimeNorm = string.IsNullOrWhiteSpace(mime) ? "image/tiff" : mime;
        // Coverages can be large: they share the Heavy lane with thumbnails. A render libddb refuses (above the raster
        // budget of one request) reaches the client in the words of this service, not those of libddb
        try
        {
            return await _gate.RunAsync(NativeLane.Heavy, () => DdbWrapper.RenderRasterRegion(src, bbox, crs.Code,
                width, height, mimeNorm, bands, outputCrs?.Code), ct);
        }
        catch (DdbInvalidArgumentsException ex)
        {
            throw WcsRenderRefusal.ToOgcException(ex, outputCrs, (sizeParameters ?? WcsSizeParameters.Unnamed).Pixels);
        }
    }

    /// <summary>Cache key of a WCS document of the dataset (see <c>IOgcLayerCatalog.CacheKeyAsync</c>).</summary>
    public Task<string> CacheKeyAsync(string orgSlug, string dsSlug, string kind, string? detail,
        CancellationToken ct = default) =>
        LayerCatalog.CacheKeyAsync(orgSlug, dsSlug, kind, detail, ct);

    /// <summary>Absolute base URL of the WCS endpoint for the current request (no trailing '?').</summary>
    public string GetBaseUrl(string orgSlug, string dsSlug, string? folderPath)
        => GetServiceUrl(orgSlug, dsSlug, "wcs", folderPath);
}