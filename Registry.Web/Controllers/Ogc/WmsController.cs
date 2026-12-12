using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Exceptions;
using Registry.Web.Filters;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Ogc;

namespace Registry.Web.Controllers.Ogc;

/// <summary>WMS 1.3.0 controller (with best-effort 1.1.1 negotiation).</summary>
[ApiController]
[BasicAuthentication]
[ServiceFilter(typeof(OgcAuthorizationFilter))]
[TypeFilter(typeof(OgcExceptionFilter))]
[ProducesResponseType(typeof(string), StatusCodes.Status400BadRequest, "text/xml", "application/xml")]
[ProducesResponseType(typeof(string), StatusCodes.Status401Unauthorized, "text/xml", "application/xml")]
[ProducesResponseType(typeof(string), StatusCodes.Status403Forbidden, "text/xml", "application/xml")]
[ProducesResponseType(typeof(string), StatusCodes.Status404NotFound, "text/xml", "application/xml")]
[ProducesResponseType(typeof(string), StatusCodes.Status503ServiceUnavailable, "text/xml", "application/xml")]
[Route(RoutesHelper.DatasetPrefix)]
public class WmsController : ControllerBaseEx
{
    private readonly WmsManager _mgr;
    public WmsController(WmsManager mgr) { _mgr = mgr; }

    /// <summary>WMS KVP request: GetCapabilities (XML), GetMap (an image) or GetFeatureInfo.</summary>
    [HttpGet("wms")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/xml", "application/xml", "text/plain", "application/json", "image/png", "image/jpeg", "image/webp")]
    public Task<IActionResult> Kvp([FromRoute] string orgSlug, [FromRoute] string dsSlug, CancellationToken ct)
        => Dispatch(orgSlug, dsSlug, null, ct);

    /// <summary>WMS KVP request for the layers of a folder of the dataset.</summary>
    [HttpGet("wms/p/{*folder}")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/xml", "application/xml", "text/plain", "application/json", "image/png", "image/jpeg", "image/webp")]
    public Task<IActionResult> KvpFolder([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string? folder, CancellationToken ct) => Dispatch(orgSlug, dsSlug, folder, ct);

    private async Task<IActionResult> Dispatch(string orgSlug, string dsSlug, string? folderPath, CancellationToken ct)
    {
        var q = Request.Query;
        OgcKvpValidator.ValidateService(q, "WMS");
        var request = OgcRequestParser.GetRequired(q, "REQUEST");
        var rawVersion = OgcRequestParser.Get(q, "VERSION");
        var version = OgcRequestParser.NegotiateWmsVersion(rawVersion);
        switch (request.ToUpperInvariant())
        {
            case "GETCAPABILITIES":
                return Content(await _mgr.GetCapabilitiesAsync(orgSlug, dsSlug, version, folderPath, ct: ct),
                    "text/xml; charset=utf-8");

            case "GETMAP":
            {
                if (string.IsNullOrWhiteSpace(rawVersion))
                    throw new OgcException("MissingParameterValue", "VERSION is required for GetMap", 400, "VERSION");
                var layers = OgcRequestParser.GetList(q, "LAYERS") ?? [];
                var styles = OgcRequestParser.GetList(q, "STYLES") ?? [];
                var crs = Crs(q, version);
                // As sent: WmsValidator refuses a size outside [1, MaxDim] (never drawn at another size)
                var width = OgcRequestParser.GetInt(q, "WIDTH", 256);
                var height = OgcRequestParser.GetInt(q, "HEIGHT", 256);
                var format = OgcRequestParser.GetValue(q, "FORMAT") ?? "image/png";
                var bg = OgcRequestParser.GetValue(q, "BGCOLOR");
                var transparent = OgcRequestParser.GetValue(q, "TRANSPARENT");

                // Validate cheap parameters BEFORE BBOX parsing so the most common
                // CITE failure modes (missing CRS, bad FORMAT, oversized WIDTH/HEIGHT)
                // surface with their specific OGC exception code instead of being
                // masked by an "InvalidParameterValue: BBOX" from ParseBbox.
                WmsValidator.ValidateLayers(layers);
                WmsValidator.ValidateCrs(crs);
                WmsValidator.ValidateMapFormat(format);
                WmsValidator.ValidateDimensions(width, height);
                WmsValidator.ValidateBackground(bg);
                var trans = WmsValidator.ParseTransparent(transparent);

                var bboxStr = OgcRequestParser.GetRequiredValue(q, "BBOX");
                var (bbox, resolvedCrs) = OgcRequestParser.ParseBbox(bboxStr, crs, version);
                var bytes = await _mgr.GetMapAsync(orgSlug, dsSlug, layers, styles, bbox, resolvedCrs,
                    width, height, format, bg, trans, ct: ct);
                return File(bytes, format);
            }

            case "GETFEATUREINFO":
            {
                var queryLayers = OgcRequestParser.GetList(q, "QUERY_LAYERS")
                                  ?? OgcRequestParser.GetList(q, "LAYERS")
                                  ?? [];
                if (queryLayers.Length == 0)
                    throw new OgcException("MissingParameterValue", "QUERY_LAYERS required", 400, "QUERY_LAYERS");
                var crs = Crs(q, version);
                // As sent: WmsValidator refuses a size outside [1, MaxDim] (never drawn at another size)
                var width = OgcRequestParser.GetInt(q, "WIDTH", 256);
                var height = OgcRequestParser.GetInt(q, "HEIGHT", 256);
                WmsValidator.ValidateCrs(crs);
                WmsValidator.ValidateDimensions(width, height);

                var bboxStr = OgcRequestParser.GetRequiredValue(q, "BBOX");
                var (bbox, resolvedCrs) = OgcRequestParser.ParseBbox(bboxStr, crs, version);
                var iKey = version == "1.3.0" ? "I" : "X";
                var jKey = version == "1.3.0" ? "J" : "Y";
                var iRaw = OgcRequestParser.GetRequiredValue(q, iKey);
                var jRaw = OgcRequestParser.GetRequiredValue(q, jKey);
                if (!int.TryParse(iRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i)
                    || i < 0 || i >= width)
                    throw new OgcException("InvalidPoint", FormattableString.Invariant($"{iKey} must be in [0,{width - 1}]"), 400, iKey);
                if (!int.TryParse(jRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var j)
                    || j < 0 || j >= height)
                    throw new OgcException("InvalidPoint", FormattableString.Invariant($"{jKey} must be in [0,{height - 1}]"), 400, jKey);
                var info = OgcRequestParser.GetValue(q, "INFO_FORMAT") ?? "application/json";
                WmsValidator.ValidateInfoFormat(info);
                var body = await _mgr.GetFeatureInfoAsync(orgSlug, dsSlug, queryLayers[0], bbox, resolvedCrs,
                    width, height, i, j, info, ct: ct);
                return Content(body, info);
            }

            default:
                throw new OgcException("OperationNotSupported",
                    $"WMS REQUEST '{request}' not supported", 400, "REQUEST");
        }
    }

    // The CRS of the request: CRS in 1.3.0, SRS in 1.1.1, EPSG:4326 when it names none
    private static string Crs(IQueryCollection q, string version) =>
        OgcRequestParser.GetValue(q, version == "1.3.0" ? "CRS" : "SRS") ?? "EPSG:4326";
}
