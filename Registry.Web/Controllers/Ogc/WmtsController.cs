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

/// <summary>WMTS 1.0.0 controller - KVP + RESTful tile retrieval.</summary>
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
public class WmtsController : ControllerBaseEx
{
    private readonly WmtsManager _mgr;

    public WmtsController(WmtsManager mgr)
    {
        _mgr = mgr;
    }

    /// <summary>WMTS 1.0.0 KVP request. It answers GetCapabilities (XML), GetTile (an image or a vector tile) or GetFeatureInfo.</summary>
    [HttpGet("wmts")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/xml", "application/xml", "image/png", "image/jpeg", "application/vnd.mapbox-vector-tile")]
    public async Task<IActionResult> Kvp([FromRoute] string orgSlug, [FromRoute] string dsSlug, CancellationToken ct)
        => await Dispatch(orgSlug, dsSlug, folderPath: null, ct);

    /// <summary>WMTS KVP request for the layers of a folder of the dataset.</summary>
    [HttpGet("wmts/p/{*folder}")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "text/xml", "application/xml", "image/png", "image/jpeg", "application/vnd.mapbox-vector-tile")]
    public async Task<IActionResult> KvpFolder([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string? folder, CancellationToken ct) => await Dispatch(orgSlug, dsSlug, folder, ct);

    private static readonly string[] SupportedRequests =
        ["GetCapabilities", "GetTile", "GetFeatureInfo"];

    private async Task<IActionResult> Dispatch(string orgSlug, string dsSlug, string? folderPath, CancellationToken ct)
    {
        var q = Request.Query;
        OgcKvpValidator.ValidateService(q, "WMTS");
        var request = OgcKvpValidator.ValidateRequest(q, SupportedRequests);
        switch (request)
        {
            case "GetCapabilities":
            {
                var sections = WmtsConformance.ParseSections(OgcRequestParser.GetValue(q, "SECTIONS", "sections"));
                var xml = await _mgr.GetCapabilitiesAsync(orgSlug, dsSlug,
                    sections?.Count > 0 ? (System.Collections.Generic.IReadOnlyCollection<string>)sections : null,
                    folderPath, ct: ct);
                return Content(xml, "text/xml; charset=utf-8");
            }
            case "GetTile":
            {
                var layer = OgcRequestParser.GetRequiredValue(q, "LAYER", "layer");
                var style = OgcRequestParser.GetRequiredValue(q, "STYLE", "style");
                var format = OgcRequestParser.GetRequiredValue(q, "FORMAT", "format");
                var tms = OgcRequestParser.GetRequiredValue(q, "TILEMATRIXSET", "tileMatrixSet");
                var zRaw = OgcRequestParser.GetRequiredValue(q, "TILEMATRIX", "tileMatrix");
                var rowRaw = OgcRequestParser.GetRequiredValue(q, "TILEROW", "tileRow");
                var colRaw = OgcRequestParser.GetRequiredValue(q, "TILECOL", "tileCol");

                WmtsConformance.ValidateStyle(style);
                WmtsConformance.ValidateTileMatrixSet(tms);

                // The matrix first: the row and the column of a matrix the set does not have (a row of 2^98 for a
                // TileMatrix of 99, which is no integer here) are refused for the matrix
                var z = ParseIntOrThrow(zRaw, "tileMatrix");
                WmtsConformance.ValidateTileMatrix(z);
                var row = ParseIntOrThrow(rowRaw, "tileRow");
                var col = ParseIntOrThrow(colRaw, "tileCol");

                var bytes = await _mgr.GetTileAsync(orgSlug, dsSlug, layer, style, tms, z, col, row, format, ct: ct);
                return File(bytes, format);
            }
            default:
                // ValidateRequest already filtered to SupportedRequests; unreachable for valid inputs.
                throw new OgcException("OperationNotSupported",
                    $"WMTS REQUEST '{request}' not implemented", 501, "request");
        }
    }

    private static int ParseIntOrThrow(string raw, string locator)
    {
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var v) || v < 0)
            throw new OgcException("InvalidParameterValue",
                $"Parameter '{locator}' value '{raw}' is not a non-negative integer", 400, locator);
        return v;
    }

    /// <summary>WMTS 1.0.0 RESTful tile.</summary>
    [HttpGet("wmts/1.0.0/{layer}/{style}/{tms}/{z:int}/{y:int}/{x:int}.{ext:regex(" + WmtsConformance.RestfulExtensionPattern + ")}")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "image/png", "image/jpeg", "application/vnd.mapbox-vector-tile")]
    public async Task<IActionResult> Restful([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string layer, [FromRoute] string style, [FromRoute] string tms,
        [FromRoute] int z, [FromRoute] int y, [FromRoute] int x, [FromRoute] string ext, CancellationToken ct)
    {
        var format = WmtsConformance.FormatForExtension(ext) ?? "image/png";
        // Route values may arrive percent-encoded when the layer identifier contains '/' (e.g. "folder%2Ffile.shp").
        layer = Uri.UnescapeDataString(layer);
        var bytes = await _mgr.GetTileAsync(orgSlug, dsSlug, layer, style, tms, z, x, y, format, ct: ct);
        return File(bytes, format);
    }
}
