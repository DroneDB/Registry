using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Registry.Ports.Json;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Utilities.Ogc;

namespace Registry.Web.Services.Managers;

/// <summary>
/// OGC API – Features manager (JSON-based REST).
/// </summary>
public class OgcApiFeaturesManager : OgcManagerBase
{
    private readonly ILogger<OgcApiFeaturesManager> _logger;

    public OgcApiFeaturesManager(OgcManagerDependencies dependencies, ILogger<OgcApiFeaturesManager> logger)
        : base(dependencies)
    {
        _logger = logger;
    }

    public Task<OgcConformanceDto> GetConformanceAsync() => Task.FromResult(new OgcConformanceDto());

    /// <summary>The absolute URL of the OGC API of the dataset, the base of every link of its documents
    /// (<see cref="OgcManagerBase.GetServiceUrl"/>).</summary>
    public string ApiUrl(string orgSlug, string dsSlug) => GetServiceUrl(orgSlug, dsSlug, "ogcapi");

    public async Task<OgcApiLandingDto> GetLandingAsync(string orgSlug, string dsSlug, string baseUrl,
        CancellationToken ct = default)
    {
        await ResolveAsync(orgSlug, dsSlug, ct);
        var b = baseUrl.TrimEnd('/');
        return new OgcApiLandingDto
        {
            Title = Title(orgSlug, dsSlug),
            Links =
            [
                new() { Href = $"{b}/", Rel = "self", Type = "application/json" },
                // The definition of the API (OGC 17-069r4 §7.2.4): QGIS opens no layer of a landing page without it
                new()
                {
                    Href = $"{b}/api", Rel = "service-desc", Type = OgcApiFeaturesConformance.OpenApiMediaType,
                    Title = "The definition of the API (OpenAPI 3.0)"
                },
                new() { Href = $"{b}/conformance", Rel = "conformance", Type = "application/json" },
                new() { Href = $"{b}/collections", Rel = "data", Type = "application/json" }
            ]
        };
    }

    /// <summary>The definition of the API of the dataset (<see cref="OgcApiDefinition"/>), whose landing page is
    /// <paramref name="baseUrl"/>.</summary>
    public async Task<string> GetApiDefinitionAsync(string orgSlug, string dsSlug, string baseUrl,
        CancellationToken ct = default)
    {
        await ResolveAsync(orgSlug, dsSlug, ct);
        return OgcApiDefinition.Build(baseUrl.TrimEnd('/'), Title(orgSlug, dsSlug));
    }

    private static string Title(string orgSlug, string dsSlug) => $"OGC API for {orgSlug}/{dsSlug}";

    public async Task<OgcApiCollectionsDto> GetCollectionsAsync(string orgSlug, string dsSlug, string baseUrl,
        CancellationToken ct = default)
    {
        await ResolveAsync(orgSlug, dsSlug, ct);
        var layers = await LayerCatalog.GetLayersAsync(orgSlug, dsSlug, ct: ct);
        var b = baseUrl.TrimEnd('/');
        var dto = new OgcApiCollectionsDto
        {
            Links = [new() { Href = $"{b}/collections", Rel = "self", Type = "application/json" }]
        };
        // A raster without a COG is left out, as from the capabilities of the other OGC services
        foreach (var l in layers.Where(l => !IsUnbuiltRaster(l)))
        {
            dto.Collections.Add(BuildCollection(l, b));
        }
        return dto;
    }

    /// <exception cref="OgcException">NotFound (404) for a collection the dataset does not have.</exception>
    public async Task<OgcApiCollectionDto> GetCollectionAsync(string orgSlug, string dsSlug,
        string collectionId, string baseUrl, CancellationToken ct = default)
    {
        var name = Uri.UnescapeDataString(collectionId);
        await ResolveAsync(orgSlug, dsSlug, ct);
        // Local layers (no CRS) resolve here and in items for the Hub's local viewer; they are
        // never listed in /collections.
        var layer = await LayerCatalog.ResolveAsync(orgSlug, dsSlug, name, includeLocal: true, ct: ct);
        // A raster without a COG is not found, as it is not in /collections
        return layer == null || IsUnbuiltRaster(layer)
            ? throw OgcApiFeaturesConformance.UnknownCollection(collectionId)
            : BuildCollection(layer, baseUrl.TrimEnd('/'));
    }

    /// <summary>
    /// The page of <paramref name="limit"/> features from <paramref name="offset"/> (<see cref="OgcPaging"/>) of the
    /// features of the collection whose geometry intersects <paramref name="bbox"/> (all of them without one), in the
    /// order of their id: the GeoJSON feature collection with numberMatched, numberReturned and the links of the pages
    /// around it (<see cref="OgcApiItemsPage"/>), so that a client that follows <c>next</c> reads every feature.
    /// </summary>
    public async Task<string> GetItemsAsync(string orgSlug, string dsSlug, string collectionId,
        double[]? bbox, int limit, int offset, CancellationToken ct = default)
    {
        limit = limit <= 0 ? OgcPaging.DefaultCount : Math.Min(limit, OgcPaging.MaxCount);
        if (offset < 0) offset = 0;

        var (gpkg, layer) = await ResolveFeatureCollectionAsync(orgSlug, dsSlug, collectionId, ct);
        if (layer.IsLocal && bbox != null)
            throw new OgcException("InvalidParameterValue",
                "This collection has no coordinate system (local drawing coordinates); bbox is not supported",
                400, "bbox");

        // The page and the count of one selection: DroneDB pages the features the count counts
        var query = new VectorQuery(layer.InnerLayerName, bbox, bbox != null ? OgcCrs.Wgs84Code : null,
            MaxFeatures: limit, StartIndex: offset);
        var page = DdbWrapper.QueryVector(gpkg, query);
        var matched = DdbWrapper.CountVector(gpkg, query);

        var request = HttpContext?.HttpContext?.Request;
        var keys = OgcApiFeaturesConformance.Paging;
        var self = request != null ? OgcPaging.PageUrl(request, PublicOrigin, keys, offset, limit) : string.Empty;
        return OgcApiItemsPage.Write(page, matched, self,
            OgcPaging.Links(request, PublicOrigin, keys, offset, limit, matched));
    }

    /// <exception cref="OgcException">NotFound (404) for a feature the collection does not have (an id that is not
    /// the id of a feature included).</exception>
    public async Task<string> GetItemAsync(string orgSlug, string dsSlug, string collectionId, string featureId,
        CancellationToken ct = default)
    {
        var (gpkg, layer) = await ResolveFeatureCollectionAsync(orgSlug, dsSlug, collectionId, ct);

        // Feature ids are the GeoPackage fids (GeoJSON "id"): one primary-key read
        if (!long.TryParse(featureId, NumberStyles.None, CultureInfo.InvariantCulture, out var fid))
            throw UnknownFeature(collectionId, featureId);

        var items = DdbWrapper.QueryVector(gpkg, new VectorQuery(layer.InnerLayerName, Fids: [fid], MaxFeatures: 1));
        using var collection = JsonDocument.Parse(items);
        return collection.RootElement.Member("features") is { ValueKind: JsonValueKind.Array } features &&
               features.GetArrayLength() > 0
            ? features[0].GetRawText()
            : throw UnknownFeature(collectionId, featureId);
    }

    private static OgcException UnknownFeature(string collectionId, string featureId) =>
        new("NotFound", $"Feature '{featureId}' not found in collection '{collectionId}'", 404, "featureId");

    /// <summary>The GeoPackage and layer of a vector collection (local layers included).</summary>
    private async Task<(string Gpkg, OgcLayerDto Layer)> ResolveFeatureCollectionAsync(string orgSlug, string dsSlug,
        string collectionId, CancellationToken ct)
    {
        var name = Uri.UnescapeDataString(collectionId);
        var (_, ddb) = await ResolveAsync(orgSlug, dsSlug, ct);
        var layer = await LayerCatalog.ResolveAsync(orgSlug, dsSlug, name, includeLocal: true, ct: ct)
                    ?? throw OgcApiFeaturesConformance.UnknownCollection(collectionId);
        if (layer.EntryType != EntryType.Vector)
            throw new OgcException("OperationNotSupported",
                "OGC API – Features supports only Vector layers", 400, "collectionId");
        return (ResolveVectorArtifact(ddb, layer), layer);
    }

    private static OgcApiCollectionDto BuildCollection(OgcLayerDto layer, string baseUrl)
    {
        var id = Uri.EscapeDataString(layer.Name);
        return new OgcApiCollectionDto
        {
            Id = id,
            // A collection without a title is shown by its name, the id before it is URL-encoded
            Title = string.IsNullOrWhiteSpace(layer.Title) ? layer.Name : layer.Title,
            ItemType = layer.EntryType == EntryType.Vector ? "feature" : "coverage",
            Extent = layer.BboxWgs84 != null
                ? new OgcApiExtentDto
                {
                    Spatial = new OgcApiSpatialExtentDto { Bbox = [layer.BboxWgs84] }
                }
                : null,
            Links =
            [
                new() { Href = $"{baseUrl}/collections/{id}", Rel = "self", Type = "application/json" },
                new()
                {
                    Href = $"{baseUrl}/collections/{id}/items", Rel = "items",
                    Type = "application/geo+json"
                }
            ]
        };
    }
}

