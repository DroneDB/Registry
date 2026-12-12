using System;
using System.Globalization;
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
/// WCS 1.1.1 protocol handler (OGC 07-067r5). Uses OWS Common 1.1 for envelope/ServiceIdentification
/// and the WCS 1.1 grid model (GridBaseCRS / GridOrigin / GridOffsets). GetCoverage returns raw bytes
/// in the requested MIME (we deliberately skip the multipart/related envelope: when one coverage is
/// requested a single image stream is the most interoperable answer for QGIS and gdalwcs.)
/// </summary>
public sealed class WcsProtocol11Handler : IWcsProtocolHandler
{
    public string Version => "1.1.1";

    private readonly WcsCoverageService _svc;
    private readonly IRecordCache _records;

    // The parameter that names the coverage in WCS 1.1, the locator of every refusal about it
    private const string IdentifierParameter = "Identifier";

    private const string NsWcs = "http://www.opengis.net/wcs/1.1";
    private const string NsOws = "http://www.opengis.net/ows/1.1";
    private const string NsXlink = "http://www.w3.org/1999/xlink";
    private const string Utf8XmlDecl = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";
    private static readonly RecordCacheOptions CapabilitiesCache = RecordCacheOptions.For(TimeSpan.FromMinutes(5));

    public WcsProtocol11Handler(WcsCoverageService svc, IRecordCache records)
    {
        _svc = svc;
        _records = records;
    }

    public async Task<string> GetCapabilitiesAsync(string orgSlug, string dsSlug, string? folderPath,
        CancellationToken ct = default)
    {
        var key = await _svc.CacheKeyAsync(orgSlug, dsSlug, "caps-wcs11-v1", folderPath, ct);
        return await _records.GetOrCreateRecordAsync(key, async token =>
        {
            var (_, layers) = await _svc.GetCoveragesAsync(orgSlug, dsSlug, folderPath, token);
            var baseUrl = _svc.GetBaseUrl(orgSlug, dsSlug, folderPath);

            var sb = new StringBuilder();
            await using (var w = XmlWriter.Create(sb,
                new XmlWriterSettings { Indent = true, Async = true, OmitXmlDeclaration = true }))
            {
                await w.WriteStartElementAsync("wcs", "Capabilities", NsWcs);
                await w.WriteAttributeStringAsync("xmlns", "ows", null, NsOws);
                await w.WriteAttributeStringAsync("xmlns", "xlink", null, NsXlink);
                w.WriteAttributeString("version", "1.1.1");

                // ows:ServiceIdentification
                await w.WriteStartElementAsync("ows", "ServiceIdentification", NsOws);
                await w.WriteElementStringAsync("ows", "Title", NsOws, $"DroneDB WCS - {orgSlug}/{dsSlug}");
                await w.WriteElementStringAsync("ows", "ServiceType", NsOws, "WCS");
                await w.WriteElementStringAsync("ows", "ServiceTypeVersion", NsOws, "1.1.1");
                await w.WriteElementStringAsync("ows", "ServiceTypeVersion", NsOws, "1.1.0");
                await w.WriteEndElementAsync();

                // ows:OperationsMetadata
                await w.WriteStartElementAsync("ows", "OperationsMetadata", NsOws);
                foreach (var op in WcsConformance.Operations)
                {
                    await w.WriteStartElementAsync("ows", "Operation", NsOws);
                    w.WriteAttributeString("name", op);
                    await w.WriteStartElementAsync("ows", "DCP", NsOws);
                    await w.WriteStartElementAsync("ows", "HTTP", NsOws);
                    await w.WriteStartElementAsync("ows", "Get", NsOws);
                    await w.WriteAttributeStringAsync("xlink", "href", NsXlink, baseUrl + "?");
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                    await w.WriteEndElementAsync();
                }
                await w.WriteEndElementAsync();

                // wcs:Contents
                await w.WriteStartElementAsync("wcs", "Contents", null);
                foreach (var l in layers)
                {
                    await w.WriteStartElementAsync("wcs", "CoverageSummary", null);
                    await w.WriteElementStringAsync("ows", "Title", NsOws,
                        string.IsNullOrEmpty(l.Title) ? l.Name : l.Title);
                    if (l.BboxWgs84 != null)
                    {
                        await w.WriteStartElementAsync("ows", "WGS84BoundingBox", NsOws);
                        await w.WriteElementStringAsync("ows", "LowerCorner", NsOws,
                            FormattableString.Invariant($"{l.BboxWgs84[0]} {l.BboxWgs84[1]}"));
                        await w.WriteElementStringAsync("ows", "UpperCorner", NsOws,
                            FormattableString.Invariant($"{l.BboxWgs84[2]} {l.BboxWgs84[3]}"));
                        await w.WriteEndElementAsync();
                    }
                    await w.WriteElementStringAsync("wcs", "Identifier", null, OgcNames.ToNcName(l.Name));
                    foreach (var f in WcsConformance.SupportedFormats)
                        await w.WriteElementStringAsync("wcs", "SupportedFormat", null, f);
                    await w.WriteEndElementAsync();
                }
                await w.WriteEndElementAsync();

                await w.WriteEndElementAsync(); // wcs:Capabilities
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
        var ids = (coverageIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var (ddb, resolved) = await _svc.ResolveCoveragesAsync(orgSlug, dsSlug, ids, IdentifierParameter, ct);

        var sb = new StringBuilder();
        await using (var w = XmlWriter.Create(sb,
            new XmlWriterSettings { Indent = true, Async = true, OmitXmlDeclaration = true }))
        {
            await w.WriteStartElementAsync("wcs", "CoverageDescriptions", NsWcs);
            await w.WriteAttributeStringAsync("xmlns", "ows", null, NsOws);
            await w.WriteAttributeStringAsync("xmlns", "xlink", null, NsXlink);

            foreach (var (id, layer) in resolved)
                await WriteCoverageDescriptionAsync(w, ddb, id, layer, ct);

            await w.WriteEndElementAsync();
            await w.WriteEndDocumentAsync();
            await w.FlushAsync();
        }
        return Utf8XmlDecl + StripDeclaration(sb.ToString());
    }

    private async Task WriteCoverageDescriptionAsync(XmlWriter w, IDDB ddb, string id, OgcLayerDto layer,
        CancellationToken ct)
    {
        var bbox = layer.BboxWgs84 ?? [-180.0, -90.0, 180.0, 90.0];
        var info = await _svc.DescribeRasterAsync(ddb, layer, ct);
        var grid = WcsCoverageService.NativeGrid(info, bbox);

        await w.WriteStartElementAsync("wcs", "CoverageDescription", null);
        await w.WriteElementStringAsync("ows", "Title", NsOws,
            string.IsNullOrEmpty(layer.Title) ? layer.Name : layer.Title);
        await w.WriteElementStringAsync("wcs", "Identifier", null, OgcNames.ToNcName(id));

        // Domain. The grid is described in CRS84, longitude first; GetCoverage reads a BoundingBox in the order of the CRS
        // it names (OWS Common 1.1), so the box is given in every CRS the coverage is served in, each in its own order:
        // latitude first for urn:ogc:def:crs:EPSG::4326, the order a client (QGIS) sends back. A grid origin is the
        // position of a grid point, the centre of the first pixel, and the boxes are those of the grid points: a client
        // takes the size of the grid from them (the span over the offset, plus one). CRS84 comes first: GDAL takes the
        // size from the first box in the CRS of the grid
        var gridPoints = new[] { bbox[0] + grid.Dx / 2, bbox[1] + grid.Dy / 2, bbox[2] - grid.Dx / 2, bbox[3] - grid.Dy / 2 };
        await w.WriteStartElementAsync("wcs", "Domain", null);
        await w.WriteStartElementAsync("wcs", "SpatialDomain", null);
        foreach (var urn in OgcCrs.SupportedUrns11)
        {
            var crs = OgcCrs.Parse(urn)!;
            var box = crs.Written(OgcCrs.Crs84.Project(gridPoints, crs));
            await w.WriteStartElementAsync("ows", "BoundingBox", NsOws);
            w.WriteAttributeString("crs", urn);
            w.WriteAttributeString("dimensions", "2");
            await w.WriteElementStringAsync("ows", "LowerCorner", NsOws, FormattableString.Invariant($"{box[0]} {box[1]}"));
            await w.WriteElementStringAsync("ows", "UpperCorner", NsOws, FormattableString.Invariant($"{box[2]} {box[3]}"));
            await w.WriteEndElementAsync();
        }

        // GridCRS
        await w.WriteStartElementAsync("wcs", "GridCRS", null);
        await w.WriteElementStringAsync("wcs", "GridBaseCRS", null, OgcCrs.Crs84Urn);
        await w.WriteElementStringAsync("wcs", "GridType", null,
            "urn:ogc:def:method:WCS:1.1:2dGridIn2dCrs");
        var (originLon, originLat) = grid.FirstCellCentre(bbox);
        await w.WriteElementStringAsync("wcs", "GridOrigin", null,
            FormattableString.Invariant($"{originLon} {originLat}"));
        // 2dGridIn2dCrs: one offset vector per grid axis, two coordinates each (east, then south)
        await w.WriteElementStringAsync("wcs", "GridOffsets", null,
            FormattableString.Invariant($"{grid.Dx} 0 0 {-grid.Dy}"));
        await w.WriteElementStringAsync("wcs", "GridCS", null,
            "urn:ogc:def:cs:OGC:0.0:Grid2dSquareCS");
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync(); // SpatialDomain
        await w.WriteEndElementAsync(); // Domain

        // Range
        await w.WriteStartElementAsync("wcs", "Range", null);
        await w.WriteStartElementAsync("wcs", "Field", null);
        await w.WriteElementStringAsync("wcs", "Identifier", null, WcsCoverageBands.FieldIdentifier);
        await w.WriteStartElementAsync("wcs", "Definition", null);
        await w.WriteStartElementAsync("ows", "AnyValue", NsOws);
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();
        await w.WriteStartElementAsync("wcs", "InterpolationMethods", null);
        await w.WriteElementStringAsync("wcs", "InterpolationMethod", null, "nearest");
        await w.WriteElementStringAsync("wcs", "Default", null, "nearest");
        await w.WriteEndElementAsync();

        // The bands of the GeoTIFF GetCoverage answers, by name and in order: the keys of RangeSubset
        await w.WriteStartElementAsync("wcs", "Axis", null);
        w.WriteAttributeString("identifier", WcsCoverageBands.AxisIdentifier);
        await w.WriteStartElementAsync("wcs", "AvailableKeys", null);
        foreach (var band in WcsCoverageBands.From(info).Bands)
            await w.WriteElementStringAsync("wcs", "Key", null, band.Name);
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync();
        await w.WriteEndElementAsync(); // Field
        await w.WriteEndElementAsync(); // Range

        // SupportedCRS / SupportedFormat: CRS84, the CRS of the grid, first
        foreach (var urn in OgcCrs.SupportedUrns11)
            await w.WriteElementStringAsync("wcs", "SupportedCRS", null, urn);
        foreach (var f in WcsConformance.SupportedFormats)
            await w.WriteElementStringAsync("wcs", "SupportedFormat", null, f);

        await w.WriteEndElementAsync(); // CoverageDescription
    }

    public async Task<WcsCoverageResult> GetCoverageAsync(string orgSlug, string dsSlug, IQueryCollection query,
        CancellationToken ct = default)
    {
        var coverageId = OgcRequestParser.GetRequiredValue(query, IdentifierParameter);
        var format = OgcRequestParser.GetRequiredValue(query, "FORMAT");
        if (!WcsConformance.SupportedFormats.Contains(format, StringComparer.OrdinalIgnoreCase))
            throw new OgcException("InvalidParameterValue",
                $"format '{format}' is not supported", 400, "format");

        // WCS 1.1: BoundingBox=min1,min2,max1,max2,<crs>, in the order of the axes of the CRS (OWS Common 1.1): latitude
        // first for urn:ogc:def:crs:EPSG::4326. The output grid is in GridBaseCRS, the CRS of the box when not given
        var boundingBox = OgcRequestParser.GetRequiredValue(query, "BoundingBox");
        var (written, boxReference) = OgcRequestParser.ParseBbox(boundingBox);
        var boxCrs = SupportedCrs(boxReference, "BoundingBox");
        var gridBase = OgcRequestParser.GetValue(query, "GridBaseCRS");
        var gridCrs = gridBase == null ? boxCrs : SupportedCrs(gridBase, "GridBaseCRS");
        var bbox = boxCrs.Project(boxCrs.EastNorth(written), gridCrs);

        // Honour GridOffsets when present to derive the size; otherwise auto-size. With a grid the box is that of its
        // grid points, the centres of the outer pixels (OGC 07-067r5, as GDAL's and QGIS's clients send it): the region
        // is that box and half a pixel more on every side, which is as many pixels as the grid has
        int width = 0, height = 0;
        if (TryReadGridSteps(OgcRequestParser.GetValue(query, "GridOffsets"), gridCrs, out var stepEast, out var stepNorth))
        {
            bbox = [bbox[0] - stepEast / 2, bbox[1] - stepNorth / 2, bbox[2] + stepEast / 2, bbox[3] + stepNorth / 2];
            (width, height) = new WcsGrid(0, 0, stepEast, stepNorth).SizeOf(bbox);
        }

        var (ddb, layer) = await _svc.ResolveCoverageAsync(orgSlug, dsSlug, coverageId, IdentifierParameter, ct);
        RequireOverlap(boundingBox, boxCrs, gridCrs.Project(bbox, OgcCrs.Crs84), layer.BboxWgs84);

        // OGC 07-067r5 §9.3.2.4 - optional band subset via RangeSubset.
        var info = await _svc.ProbeRasterAsync(ddb, layer, ct);
        var bands = WcsRangeSubsetParser.ParseRangeSubset11(
            OgcRequestParser.GetValue(query, "RangeSubset"), WcsCoverageBands.From(info));

        var bytes = await _svc.RenderRegionAsync(ddb, layer, bbox, width, height, format, bands, bboxCrs: gridCrs, ct: ct);
        return new WcsCoverageResult(bytes, format);
    }

    /// <summary>
    /// Refuses a BoundingBox wholly outside the coverage before its size is known: the place is the mistake, and the size
    /// of an area far away (the axes swapped, or another place) would only be refused as too large. The refusal gives
    /// the extent of the coverage in the CRS and the axis order of the BoundingBox; a box partly outside is served.
    /// </summary>
    private static void RequireOverlap(string boundingBox, OgcCrs boxCrs, double[] boxWgs84, double[]? coverageWgs84)
    {
        if (coverageWgs84 == null) return;
        var outside = boxWgs84[2] < coverageWgs84[0] || boxWgs84[0] > coverageWgs84[2]
                      || boxWgs84[3] < coverageWgs84[1] || boxWgs84[1] > coverageWgs84[3];
        if (outside)
            throw WcsSubsetParser.OutsideTheExtent($"BoundingBox '{boundingBox}'",
                boxCrs.Written(OgcCrs.Crs84.Project(coverageWgs84, boxCrs)), "InvalidParameterValue", 400, "BoundingBox");
    }

    private static OgcCrs SupportedCrs(string reference, string parameter) =>
        OgcCrs.Parse(reference) ?? throw new OgcException("InvalidParameterValue",
            $"The CRS '{reference}' of {parameter} is not supported; use one of {string.Join(", ", OgcCrs.SupportedUrns11)}",
            400, parameter);

    /// <summary>
    /// The size of a pixel east and north from GridOffsets, written in the order of the axes of the grid CRS: two values
    /// for a 2dSimpleGrid (the offset along each axis), four for a 2dGridIn2dCrs (the offset vector of each grid axis,
    /// one of whose coordinates is 0 on a grid that is not rotated). False when there are none or they are not that.
    /// </summary>
    private static bool TryReadGridSteps(string? gridOffsets, OgcCrs crs, out double east, out double north)
    {
        east = north = 0;
        if (string.IsNullOrWhiteSpace(gridOffsets)) return false;
        var parts = gridOffsets.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i])
                || !double.IsFinite(values[i]))
                return false;

        double first, second;
        switch (values.Length)
        {
            case 2:
                (first, second) = (Math.Abs(values[0]), Math.Abs(values[1]));
                break;
            case 4:
                (first, second) = (Math.Abs(values[0]) + Math.Abs(values[2]), Math.Abs(values[1]) + Math.Abs(values[3]));
                break;
            default:
                return false;
        }

        (east, north) = crs.LatitudeFirst ? (second, first) : (first, second);
        return east > 0 && north > 0;
    }

    private static string StripDeclaration(string xml)
        => Regex.Replace(xml, @"^\s*<\?xml[^?]*\?>\s*", "");
}
