using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Utilities.Ogc;
using Registry.Web.Services.Caching;

namespace Registry.Web.Services.Managers.Wcs;

/// <summary>
/// WCS 1.0.0 protocol handler (OGC 03-065r6). Self-contained XML schema
/// (no OWS namespace), BBOX+WIDTH/HEIGHT GetCoverage encoding, short-name
/// FORMAT values (GeoTIFF/PNG/JPEG).
/// </summary>
public sealed class WcsProtocol10Handler : IWcsProtocolHandler
{
    public string Version => "1.0.0";

    private readonly WcsCoverageService _svc;
    private readonly IRecordCache _records;

    // The parameter that names the coverage in WCS 1.0, the locator of every refusal about it
    private const string CoverageParameter = "COVERAGE";

    private const string NsWcs = "http://www.opengis.net/wcs";
    private const string NsGml = "http://www.opengis.net/gml";
    private const string NsXlink = "http://www.w3.org/1999/xlink";
    private const string NsXsi = "http://www.w3.org/2001/XMLSchema-instance";
    private const string Utf8XmlDecl = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    private static readonly RecordCacheOptions CapabilitiesCache = RecordCacheOptions.For(TimeSpan.FromMinutes(5));

    public WcsProtocol10Handler(WcsCoverageService svc, IRecordCache records)
    {
        _svc = svc;
        _records = records;
    }

    public async Task<string> GetCapabilitiesAsync(string orgSlug, string dsSlug, string? folderPath,
        CancellationToken ct = default)
    {
        var key = await _svc.CacheKeyAsync(orgSlug, dsSlug, "caps-wcs10-v1", folderPath, ct);
        return await _records.GetOrCreateRecordAsync(key, async token =>
        {
            var (_, layers) = await _svc.GetCoveragesAsync(orgSlug, dsSlug, folderPath, token);
            var baseUrl = _svc.GetBaseUrl(orgSlug, dsSlug, folderPath);

            var sb = new StringBuilder();
            await using (var w = XmlWriter.Create(sb,
                new XmlWriterSettings { Indent = true, Async = true, OmitXmlDeclaration = true }))
            {
                await w.WriteStartElementAsync(null, "WCS_Capabilities", NsWcs);
                await w.WriteAttributeStringAsync("xmlns", "gml", null, NsGml);
                await w.WriteAttributeStringAsync("xmlns", "xlink", null, NsXlink);
                await w.WriteAttributeStringAsync("xmlns", "xsi", null, NsXsi);
                w.WriteAttributeString("version", "1.0.0");
                w.WriteAttributeString("updateSequence", "0");

                // Service
                await w.WriteStartElementAsync(null, "Service", NsWcs);
                await w.WriteElementStringAsync(null, "description", NsWcs,
                    $"DroneDB WCS 1.0.0 - {orgSlug}/{dsSlug}");
                await w.WriteElementStringAsync(null, "name", NsWcs, "OGC:WCS");
                await w.WriteElementStringAsync(null, "label", NsWcs,
                    $"DroneDB WCS - {orgSlug}/{dsSlug}");
                await w.WriteElementStringAsync(null, "fees", NsWcs, "NONE");
                await w.WriteElementStringAsync(null, "accessConstraints", NsWcs, "NONE");
                await w.WriteEndElementAsync();

                // Capability
                await w.WriteStartElementAsync(null, "Capability", NsWcs);
                await w.WriteStartElementAsync(null, "Request", NsWcs);
                foreach (var op in WcsConformance.Operations)
                {
                    await w.WriteStartElementAsync(null, op, NsWcs);
                    await w.WriteStartElementAsync(null, "DCPType", NsWcs);
                    await w.WriteStartElementAsync(null, "HTTP", NsWcs);
                    await w.WriteStartElementAsync(null, "Get", NsWcs);
                    await w.WriteStartElementAsync(null, "OnlineResource", NsWcs);
                    await w.WriteAttributeStringAsync("xlink", "href", NsXlink, baseUrl + "?");
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                }
                await w.WriteEndElementAsync();
                await w.WriteStartElementAsync(null, "Exception", NsWcs);
                await w.WriteElementStringAsync(null, "Format", NsWcs, "application/vnd.ogc.se_xml");
                await w.WriteEndElementAsync();
                await w.WriteEndElementAsync();

                // ContentMetadata
                await w.WriteStartElementAsync(null, "ContentMetadata", NsWcs);
                foreach (var l in layers)
                {
                    await w.WriteStartElementAsync(null, "CoverageOfferingBrief", NsWcs);
                    await w.WriteElementStringAsync(null, "name", NsWcs, OgcNames.ToNcName(l.Name));
                    await w.WriteElementStringAsync(null, "label", NsWcs,
                        string.IsNullOrEmpty(l.Title) ? l.Name : l.Title);
                    if (l.BboxWgs84 != null)
                        await WriteLonLatEnvelopeAsync(w, l.BboxWgs84);
                    await w.WriteEndElementAsync();
                }
                await w.WriteEndElementAsync();

                await w.WriteEndElementAsync(); // WCS_Capabilities
                await w.WriteEndDocumentAsync();
                await w.FlushAsync();
            }
            var xml = Utf8XmlDecl + StripDeclaration(sb.ToString());
            return xml;
        }, CapabilitiesCache, ct);
    }

    public async Task<string> DescribeCoverageAsync(string orgSlug, string dsSlug, string coverageIds,
        CancellationToken ct = default)
    {
        // WCS 1.0 §6.3.1: COVERAGE is comma-separated; omitted = all coverages.
        string[] ids;
        if (string.IsNullOrWhiteSpace(coverageIds))
        {
            var (_, all) = await _svc.GetCoveragesAsync(orgSlug, dsSlug, null, ct);
            ids = [.. all.Select(l => l.Name)];
        }
        else
        {
            ids = coverageIds.Split(',', StringSplitOptions.RemoveEmptyEntries);
        }

        var (ddb, resolved) = await _svc.ResolveCoveragesAsync(orgSlug, dsSlug, ids, CoverageParameter, ct);

        var sb = new StringBuilder();
        await using (var w = XmlWriter.Create(sb,
            new XmlWriterSettings { Indent = true, Async = true, OmitXmlDeclaration = true }))
        {
            await w.WriteStartElementAsync(null, "CoverageDescription", NsWcs);
            await w.WriteAttributeStringAsync("xmlns", "gml", null, NsGml);
            await w.WriteAttributeStringAsync("xmlns", "xlink", null, NsXlink);
            w.WriteAttributeString("version", "1.0.0");
            w.WriteAttributeString("updateSequence", "0");

            foreach (var (id, layer) in resolved)
                await WriteCoverageOfferingAsync(w, ddb, id, layer, ct);

            await w.WriteEndElementAsync();
            await w.WriteEndDocumentAsync();
            await w.FlushAsync();
        }
        return Utf8XmlDecl + StripDeclaration(sb.ToString());
    }

    private async Task WriteCoverageOfferingAsync(XmlWriter w, IDDB ddb, string id, OgcLayerDto layer,
        CancellationToken ct)
    {
        var bbox = layer.BboxWgs84 ?? [-180.0, -90.0, 180.0, 90.0];
        var info = await _svc.DescribeRasterAsync(ddb, layer, ct);
        var grid = WcsCoverageService.NativeGrid(info, bbox);
        var rWidth = grid.Width;
        var rHeight = grid.Height;

        await w.WriteStartElementAsync(null, "CoverageOffering", NsWcs);
        await w.WriteElementStringAsync(null, "name", NsWcs, OgcNames.ToNcName(id));
        await w.WriteElementStringAsync(null, "label", NsWcs,
            string.IsNullOrEmpty(layer.Title) ? layer.Name : layer.Title);
        await WriteLonLatEnvelopeAsync(w, bbox);

        // domainSet → spatialDomain (gml:Envelope + gml:RectifiedGrid)
        await w.WriteStartElementAsync(null, "domainSet", NsWcs);
        await w.WriteStartElementAsync(null, "spatialDomain", NsWcs);
        await w.WriteStartElementAsync("gml", "Envelope", NsGml);
        w.WriteAttributeString("srsName", "EPSG:4326");
        await w.WriteElementStringAsync("gml", "pos", NsGml,
            FormattableString.Invariant($"{bbox[0]} {bbox[1]}"));
        await w.WriteElementStringAsync("gml", "pos", NsGml,
            FormattableString.Invariant($"{bbox[2]} {bbox[3]}"));
        await w.WriteEndElementAsync();

        await w.WriteStartElementAsync("gml", "RectifiedGrid", NsGml);
        w.WriteAttributeString("dimension", "2");
        await w.WriteStartElementAsync("gml", "limits", NsGml);
        await w.WriteStartElementAsync("gml", "GridEnvelope", NsGml);
        await w.WriteElementStringAsync("gml", "low", NsGml, "0 0");
        await w.WriteElementStringAsync("gml", "high", NsGml,
            FormattableString.Invariant($"{rWidth - 1} {rHeight - 1}"));
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();
        await w.WriteElementStringAsync("gml", "axisName", NsGml, "x");
        await w.WriteElementStringAsync("gml", "axisName", NsGml, "y");
        // The origin of a RectifiedGrid is its first grid point, the centre of the first cell: GDAL and QGIS place the
        // coverage from it, so the outer corner would move it half a pixel. The Envelope above is the outer extent
        var (originLon, originLat) = grid.FirstCellCentre(bbox);
        await w.WriteStartElementAsync("gml", "origin", NsGml);
        await w.WriteElementStringAsync("gml", "pos", NsGml,
            FormattableString.Invariant($"{originLon} {originLat}"));
        await w.WriteEndElementAsync();
        await w.WriteElementStringAsync("gml", "offsetVector", NsGml,
            FormattableString.Invariant($"{grid.Dx} 0"));
        await w.WriteElementStringAsync("gml", "offsetVector", NsGml,
            FormattableString.Invariant($"0 {-grid.Dy}"));
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();

        // rangeSet
        await w.WriteStartElementAsync(null, "rangeSet", NsWcs);
        await w.WriteStartElementAsync(null, "RangeSet", NsWcs);
        await w.WriteElementStringAsync(null, "name", NsWcs, WcsCoverageBands.FieldIdentifier);
        await w.WriteElementStringAsync(null, "label", NsWcs, "Bands");

        // The bands of the GeoTIFF GetCoverage answers, by name and in order (the BANDS extension takes them)
        await w.WriteStartElementAsync(null, "axisDescription", NsWcs);
        await w.WriteStartElementAsync(null, "AxisDescription", NsWcs);
        await w.WriteElementStringAsync(null, "name", NsWcs, WcsCoverageBands.AxisIdentifier);
        await w.WriteElementStringAsync(null, "label", NsWcs, "Band");
        await w.WriteStartElementAsync(null, "values", NsWcs);
        foreach (var band in WcsCoverageBands.From(info).Bands)
            await w.WriteElementStringAsync(null, "singleValue", NsWcs, band.Name);
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();

        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();

        // supportedCRSs
        await w.WriteStartElementAsync(null, "supportedCRSs", NsWcs);
        foreach (var crs in WcsConformance.SupportedCrs)
            await w.WriteElementStringAsync(null, "requestResponseCRSs", NsWcs, crs);
        await w.WriteElementStringAsync(null, "nativeCRSs", NsWcs, "EPSG:4326");
        await w.WriteEndElementAsync();

        // supportedFormats
        await w.WriteStartElementAsync(null, "supportedFormats", NsWcs);
        w.WriteAttributeString("nativeFormat", "GeoTIFF");
        foreach (var f in WcsConformance.SupportedFormatsWcs10)
            await w.WriteElementStringAsync(null, "formats", NsWcs, f);
        await w.WriteEndElementAsync();

        // supportedInterpolations
        await w.WriteStartElementAsync(null, "supportedInterpolations", NsWcs);
        w.WriteAttributeString("default", WcsConformance.Wcs10Interpolation);
        await w.WriteElementStringAsync(null, "interpolationMethod", NsWcs, WcsConformance.Wcs10Interpolation);
        await w.WriteEndElementAsync();

        await w.WriteEndElementAsync(); // CoverageOffering
    }

    private static async Task WriteLonLatEnvelopeAsync(XmlWriter w, double[] bbox)
    {
        await w.WriteStartElementAsync(null, "lonLatEnvelope", NsWcs);
        w.WriteAttributeString("srsName", "urn:ogc:def:crs:OGC:1.3:CRS84");
        await w.WriteElementStringAsync("gml", "pos", NsGml,
            FormattableString.Invariant($"{bbox[0]} {bbox[1]}"));
        await w.WriteElementStringAsync("gml", "pos", NsGml,
            FormattableString.Invariant($"{bbox[2]} {bbox[3]}"));
        await w.WriteEndElementAsync();
    }

    public async Task<WcsCoverageResult> GetCoverageAsync(string orgSlug, string dsSlug, IQueryCollection query,
        CancellationToken ct = default)
    {
        var coverageId = OgcRequestParser.GetRequiredValue(query, CoverageParameter);
        var rawFormat = OgcRequestParser.GetRequiredValue(query, "FORMAT");
        var mime = WcsConformance.NormalizeWcs10Format(rawFormat);
        if (!WcsConformance.SupportedFormats.Contains(mime, StringComparer.OrdinalIgnoreCase))
            throw new OgcException("InvalidParameterValue",
                $"format '{rawFormat}' is not supported", 400, "FORMAT");

        var crs = OgcRequestParser.GetRequiredValue(query, "CRS");
        if (!IsSupportedCrs(crs))
            throw new OgcException("InvalidParameterValue",
                $"CRS '{crs}' is not supported; use one of {string.Join(", ", OgcCrs.SupportedNames)}", 400, "CRS");

        // WCS 1.0 writes the BBOX x then y in the CRS it names: degrees for EPSG:4326 and CRS:84, metres for
        // EPSG:3857, which the render reads as such (read as degrees, a box in metres was nowhere)
        var boxCrs = OgcCrs.Parse(crs) ?? OgcCrs.Crs84;
        var (bbox, _) = OgcRequestParser.ParseBbox(
            OgcRequestParser.GetRequiredValue(query, "BBOX"), crs, "1.0.0");

        var interpolation = OgcRequestParser.GetValue(query, "INTERPOLATION");
        if (interpolation != null &&
            !string.Equals(interpolation.Trim(), WcsConformance.Wcs10Interpolation, StringComparison.OrdinalIgnoreCase))
            throw new OgcException("InvalidParameterValue",
                $"INTERPOLATION '{interpolation}' is not supported; use '{WcsConformance.Wcs10Interpolation}'", 400,
                "INTERPOLATION");

        // RESPONSE_CRS (WCS 1.0) overrides the output CRS without changing the
        // BBOX CRS. Falls back to RESPONSE_CRS_URI for QGIS compatibility.
        var responseCrs = OgcRequestParser.GetValue(query, "RESPONSE_CRS");
        var outputCrs = responseCrs == null
            ? OgcCrs.ParseOutput(OgcRequestParser.GetValue(query, "RESPONSE_CRS_URI"), "RESPONSE_CRS_URI")
            : OgcCrs.ParseOutput(responseCrs, "RESPONSE_CRS");

        // The limit of the size is WcsCoverageService's (FR-SHR-02): above it the answer is an exception, never a clamp
        var (width, height, sizeParameters) = GridSize(query, bbox, boxCrs, outputCrs);

        var (ddb, layer) = await _svc.ResolveCoverageAsync(orgSlug, dsSlug, coverageId, CoverageParameter, ct);

        // Optional band subset via BANDS extension (not part of WCS 1.0 proper but
        // accepted because QGIS users frequently expect it). Resolution requires
        // probing the source raster band names.
        var info = await _svc.ProbeRasterAsync(ddb, layer, ct);
        var bands = WcsRangeSubsetParser.ParseBands10(OgcRequestParser.GetValue(query, "BANDS"),
            WcsCoverageBands.From(info));

        var bytes = await _svc.RenderRegionAsync(ddb, layer, bbox, width, height, mime, bands, outputCrs, boxCrs,
            sizeParameters, ct);
        return new WcsCoverageResult(bytes, mime);
    }

    /// <summary>
    /// The size of the grid of a GetCoverage (OGC 03-065r6 §9.2.2, Table 9): WIDTH and HEIGHT in pixels, or RESX and RESY,
    /// the size of a pixel in the units of the CRS of the reply (RESPONSE_CRS, else CRS), from which the size is the
    /// span of the BBOX over the resolution, rounded, at least 1. A size that is not given is 0: the native size of the
    /// area (WcsCoverageService). The two ways cannot be mixed, RESX and RESY go together, a size is at least 1 pixel
    /// and a resolution a positive number; a RESPONSE_CRS whose extent of the box this service cannot compute (not
    /// WGS 84 nor Web Mercator) takes WIDTH and HEIGHT. The third element names the parameters that set the size, the
    /// locators of a refusal for it: WIDTH and HEIGHT, RESX and RESY, or BBOX for a side whose size is the native one of
    /// that area; a size above the pixel budget, which no side makes alone, names the first of them the request gave
    /// (WIDTH, else HEIGHT, else BBOX; RESX for a resolution).
    /// </summary>
    /// <exception cref="OgcException">400 InvalidParameterValue or MissingParameterValue, with the parameter as
    /// locator.</exception>
    private static (int Width, int Height, WcsSizeParameters Parameters) GridSize(IQueryCollection query, double[] bbox,
        OgcCrs boxCrs, OgcOutputCrs? outputCrs)
    {
        var width = OgcRequestParser.GetInt(query, "WIDTH", 0, 1, int.MaxValue);
        var height = OgcRequestParser.GetInt(query, "HEIGHT", 0, 1, int.MaxValue);
        var resX = OgcRequestParser.GetValue(query, "RESX");
        var resY = OgcRequestParser.GetValue(query, "RESY");
        if (resX == null && resY == null)
        {
            var widthParameter = width > 0 ? "WIDTH" : "BBOX";
            var heightParameter = height > 0 ? "HEIGHT" : "BBOX";
            return (width, height,
                new WcsSizeParameters(widthParameter, heightParameter, width > 0 ? widthParameter : heightParameter));
        }

        if (width > 0 || height > 0)
            throw new OgcException("InvalidParameterValue",
                "Give the size of the coverage either as WIDTH and HEIGHT or as RESX and RESY, not both", 400,
                resX != null ? "RESX" : "RESY");
        if (resX == null || resY == null)
            throw new OgcException("MissingParameterValue",
                $"{(resX == null ? "RESX" : "RESY")} is required with {(resX == null ? "RESY" : "RESX")}", 400,
                resX == null ? "RESX" : "RESY");

        var replyCrs = outputCrs == null ? boxCrs : OgcCrs.Parse(outputCrs.Code);
        if (replyCrs == null)
            throw new OgcException("InvalidParameterValue",
                $"RESX and RESY are read in the units of the reply CRS, which must be one of " +
                $"{string.Join(", ", OgcCrs.SupportedNames)} for them; ask for {outputCrs!.Reference} with WIDTH and HEIGHT",
                400, "RESX");
        var box = boxCrs.Project(bbox, replyCrs);
        return (Cells(box[2] - box[0], resX, "RESX"), Cells(box[3] - box[1], resY, "RESY"),
            new WcsSizeParameters("RESX", "RESY", "RESX"));
    }

    // The pixels of a span at a resolution: rounded, at least 1; a size above the largest integer is that integer, which
    // the limit of the size refuses
    private static int Cells(double span, string resolution, string key)
    {
        if (!double.TryParse(resolution, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value <= 0)
            throw new OgcException("InvalidParameterValue", $"{key} '{resolution}' is not a positive number", 400, key);
        var cells = Math.Round(Math.Abs(span) / value, MidpointRounding.AwayFromZero);
        return cells >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)cells);
    }

    // The CRSs DescribeCoverage lists, and CRS84 in any spelling: WCS 1.0 writes a BBOX x then y whatever the CRS, so a
    // reference whose axis order is latitude first (the URN of EPSG:4326) is not one of them
    private static bool IsSupportedCrs(string crs) =>
        WcsConformance.SupportedCrs.Any(s => string.Equals(s, crs.Trim(), StringComparison.OrdinalIgnoreCase))
        || OgcCrs.Parse(crs) == OgcCrs.Crs84;

    private static string StripDeclaration(string xml)
        => Regex.Replace(xml, @"^\s*<\?xml[^?]*\?>\s*", "");
}
