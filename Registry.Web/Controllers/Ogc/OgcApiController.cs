using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Filters;
using Registry.Web.Models;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Ogc;

namespace Registry.Web.Controllers.Ogc;

// Every error is a JSON problem with the OGC exception code (OgcServiceResolver.Report), also a refused access and a
// parameter the action cannot read: the parameters are read as text and validated by the OGC rules (OgcRequestParser,
// OgcPaging), never by the model binding of the API. The endpoints are those OgcApiDefinition describes.
/// <summary>OGC API – Features + Tiles controller (JSON REST); every error is a JSON problem with the OGC exception code.</summary>
[ApiController]
[BasicAuthentication]
[ServiceFilter(typeof(OgcAuthorizationFilter))]
[TypeFilter(typeof(OgcExceptionFilter))]
[ProducesResponseType(typeof(string), StatusCodes.Status400BadRequest, OgcApiFeaturesConformance.ProblemMediaType)]
[ProducesResponseType(typeof(string), StatusCodes.Status401Unauthorized, OgcApiFeaturesConformance.ProblemMediaType)]
[ProducesResponseType(typeof(string), StatusCodes.Status403Forbidden, OgcApiFeaturesConformance.ProblemMediaType)]
[ProducesResponseType(typeof(string), StatusCodes.Status404NotFound, OgcApiFeaturesConformance.ProblemMediaType)]
[ProducesResponseType(typeof(string), StatusCodes.Status503ServiceUnavailable, OgcApiFeaturesConformance.ProblemMediaType)]
[Route(RoutesHelper.DatasetPrefix + "/ogcapi")]
public class OgcApiController : ControllerBaseEx
{
    private readonly OgcApiFeaturesManager _features;
    private readonly OgcApiTilesManager _tiles;
    private readonly IOgcLayerCatalog _layers;

    public OgcApiController(OgcApiFeaturesManager features, OgcApiTilesManager tiles, IOgcLayerCatalog layers)
    {
        _features = features; _tiles = tiles; _layers = layers;
    }

    private string BaseUrl([FromRoute] string orgSlug, [FromRoute] string dsSlug)
        => $"{Request.Scheme}://{Request.Host}{Request.PathBase}/orgs/{orgSlug}/ds/{dsSlug}/ogcapi";

    /// <summary>The landing page: the links of the API.</summary>
    [HttpGet("")]
    [OgcApiQuery]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OgcApiLandingDto>> Landing([FromRoute] string orgSlug, [FromRoute] string dsSlug, CancellationToken ct)
        => await _features.GetLandingAsync(orgSlug, dsSlug, BaseUrl(orgSlug, dsSlug), ct: ct);

    /// <summary>The definition of the API (OpenAPI 3.0), the <c>service-desc</c> of the landing page.</summary>
    [HttpGet("api")]
    [OgcApiQuery]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK, OgcApiFeaturesConformance.OpenApiMediaType)]
    public async Task<IActionResult> Api([FromRoute] string orgSlug, [FromRoute] string dsSlug, CancellationToken ct)
        => Content(await _features.GetApiDefinitionAsync(orgSlug, dsSlug, BaseUrl(orgSlug, dsSlug), ct: ct),
            OgcApiFeaturesConformance.OpenApiMediaType);

    /// <summary>The conformance classes the API declares.</summary>
    [HttpGet("conformance")]
    [OgcApiQuery]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OgcConformanceDto>> Conformance(CancellationToken ct)
        => await _features.GetConformanceAsync();

    /// <summary>The collections (the vector layers of the dataset).</summary>
    [HttpGet("collections")]
    [OgcApiQuery]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OgcApiCollectionsDto>> Collections([FromRoute] string orgSlug, [FromRoute] string dsSlug, CancellationToken ct)
        => await _features.GetCollectionsAsync(orgSlug, dsSlug, BaseUrl(orgSlug, dsSlug), ct: ct);

    /// <summary>One collection.</summary>
    [HttpGet("collections/{collectionId}")]
    [OgcApiQuery]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OgcApiCollectionDto>> Collection([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string collectionId, CancellationToken ct)
        => await _features.GetCollectionAsync(orgSlug, dsSlug, collectionId, BaseUrl(orgSlug, dsSlug), ct: ct);

    /// <summary>The features of a collection, as a GeoJSON feature collection, a page at a time.</summary>
    /// <remarks>A page of <c>limit</c> features (1,000 when not given, at most 10,000) from <c>offset</c>, with
    /// numberMatched, numberReturned and the links of the pages around it (<c>next</c> while features are left).</remarks>
    [HttpGet("collections/{collectionId}/items")]
    [OgcApiQuery("bbox", "limit", "offset", Formats = ["json", "geojson"])]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK, OgcApiFeaturesConformance.GeoJsonMediaType)]
    public async Task<IActionResult> Items([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string collectionId,
        [FromQuery] string? bbox = null,
        [FromQuery] string? limit = null,
        [FromQuery] string? offset = null, CancellationToken ct = default)
    {
        // The binding reads an empty value as none; the shared reader refuses it, as every OGC service does
        var q = Request.Query;
        bbox ??= OgcRequestParser.GetValue(q, "bbox");
        var keys = OgcApiFeaturesConformance.Paging;
        var pageSize = OgcPaging.Count(keys.Count, limit ?? OgcRequestParser.GetValue(q, keys.Count));
        var start = OgcPaging.Start(keys.Start, offset ?? OgcRequestParser.GetValue(q, keys.Start));
        var bboxArr = bbox == null ? null : OgcRequestParser.ParseApiBbox(bbox);
        var json = await _features.GetItemsAsync(orgSlug, dsSlug, collectionId, bboxArr, pageSize, start, ct: ct);
        return Content(json, OgcApiFeaturesConformance.GeoJsonMediaType);
    }

    /// <summary>One feature of a collection, as GeoJSON.</summary>
    [HttpGet("collections/{collectionId}/items/{featureId}")]
    [OgcApiQuery(Formats = ["json", "geojson"])]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK, OgcApiFeaturesConformance.GeoJsonMediaType)]
    public async Task<IActionResult> Item([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string collectionId, [FromRoute] string featureId, CancellationToken ct)
    {
        var json = await _features.GetItemAsync(orgSlug, dsSlug, collectionId, featureId, ct: ct);
        return Content(json, OgcApiFeaturesConformance.GeoJsonMediaType);
    }

    /// <summary>The tile sets of a collection.</summary>
    [HttpGet("collections/{collectionId}/tiles")]
    [OgcApiQuery]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OgcApiTileSetsDto>> TileSets([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string collectionId, CancellationToken ct)
        => await _tiles.GetTileSetsAsync(orgSlug, dsSlug, collectionId, BaseUrl(orgSlug, dsSlug), ct: ct);

    /// <summary>One tile of a collection: a vector tile for vector layers, a PNG for rasters.</summary>
    [HttpGet("collections/{collectionId}/tiles/{tileMatrixSet}/{z:int}/{y:int}/{x:int}")]
    [OgcApiQuery(Formats = [])]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK, "application/vnd.mapbox-vector-tile", "image/png")]
    public async Task<IActionResult> Tile([FromRoute] string orgSlug, [FromRoute] string dsSlug,
        [FromRoute] string collectionId, [FromRoute] string tileMatrixSet,
        [FromRoute] int z, [FromRoute] int y, [FromRoute] int x, CancellationToken ct)
    {
        var bytes = await _tiles.GetTileAsync(orgSlug, dsSlug, collectionId, tileMatrixSet, z, x, y, ct: ct)
                    ?? throw new OgcException("NotFound",
                        FormattableString.Invariant($"No tile {z}/{y}/{x} in collection '{collectionId}'"), 404);

        // Choose the media type from the layer kind: vector layers serve MVT, rasters serve PNG.
        var layer = await _layers.ResolveAsync(orgSlug, dsSlug, System.Uri.UnescapeDataString(collectionId), ct: ct);
        var contentType = layer?.EntryType == EntryType.Vector
            ? "application/vnd.mapbox-vector-tile"
            : "image/png";
        return File(bytes, contentType);
    }
}
