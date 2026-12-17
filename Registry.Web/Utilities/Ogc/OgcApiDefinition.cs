using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The OpenAPI 3.0 definition of the OGC API of a dataset (<c>/ogcapi/api</c>, the <c>service-desc</c> of the landing
/// page, OGC 17-069r4 §7.3 and conformance class oas30): every endpoint of <c>OgcApiController</c>, its parameters,
/// answers and errors. One definition for every dataset: only the server URL, the dataset's <c>/ogcapi</c>, differs. The
/// paths are those of <see cref="Paths"/>; a test holds them equal to the routes of the controller. The page size of the
/// items (<c>limit</c>: its default and maximum, which QGIS and GDAL read here) is <see cref="OgcPaging"/>'s.
/// </summary>
public static class OgcApiDefinition
{
    /// <summary>The OpenAPI version the definition is written in.</summary>
    public const string OpenApiVersion = "3.0.3";

    private const string Json = "application/json";
    private const string MvtMediaType = "application/vnd.mapbox-vector-tile";

    /// <summary>The paths of the definition, relative to the <c>/ogcapi</c> of the dataset, in the order they are
    /// written.</summary>
    public static readonly IReadOnlyList<string> Paths =
    [
        "/",
        "/api",
        "/conformance",
        "/collections",
        "/collections/{collectionId}",
        "/collections/{collectionId}/items",
        "/collections/{collectionId}/items/{featureId}",
        "/collections/{collectionId}/tiles",
        "/collections/{collectionId}/tiles/{tileMatrixSet}/{z}/{y}/{x}"
    ];

    /// <summary>The definition of the API whose landing page is <paramref name="serverUrl"/> (the dataset's
    /// <c>/ogcapi</c>, without a trailing slash), as JSON.</summary>
    public static string Build(string serverUrl, string title)
    {
        var paths = new JsonObject
        {
            [Paths[0]] = Get("getLandingPage", "Capabilities", "The landing page: the links of the API",
                Ok("The links to the API definition, the conformance classes and the collections", Json, Ref("landingPage")),
                Param("f")),
            [Paths[1]] = Get("getApiDefinition", "Capabilities", "This definition of the API (OpenAPI 3.0)",
                Ok("The definition of the API", OgcApiFeaturesConformance.OpenApiMediaType, new JsonObject { ["type"] = "object" }),
                Param("f")),
            [Paths[2]] = Get("getConformanceDeclaration", "Capabilities", "The conformance classes the API declares",
                Ok("The URIs of the conformance classes", Json, Ref("confClasses")), Param("f")),
            [Paths[3]] = Get("getCollections", "Capabilities", "The collections: one per vector or raster layer of the dataset",
                Ok("The collections", Json, Ref("collections")), Param("f")),
            [Paths[4]] = Get("describeCollection", "Capabilities", "One collection",
                Ok("The collection", Json, Ref("collectionInfo")), Param("collectionId"), Param("f")),
            [Paths[5]] = Get("getFeatures", "Data",
                "The features of a collection of features, a page at a time (the next page is the link rel=next)",
                Ok("A page of features, with numberMatched, numberReturned and the links of the pages around it",
                    OgcApiFeaturesConformance.GeoJsonMediaType, Ref("featureCollectionGeoJSON")),
                Param("collectionId"), Param("bbox"), Param("limit"), Param("offset"), Param("itemsFormat")),
            [Paths[6]] = Get("getFeature", "Data", "One feature of a collection, by its id",
                Ok("The feature", OgcApiFeaturesConformance.GeoJsonMediaType, Ref("featureGeoJSON")),
                Param("collectionId"), Param("featureId"), Param("itemsFormat")),
            [Paths[7]] = Get("getCollectionTileSets", "Tiles", "The tile sets of a collection",
                Ok("The tile sets", Json, Ref("tileSets")), Param("collectionId"), Param("f")),
            [Paths[8]] = Get("getCollectionTile", "Tiles",
                "One tile of a collection: a vector tile for a vector layer, a PNG for a raster", Tile(),
                Param("collectionId"), Param("tileMatrixSet"), Param("z"), Param("y"), Param("x"))
        };

        return new JsonObject
        {
            ["openapi"] = OpenApiVersion,
            ["info"] = new JsonObject
            {
                ["title"] = title,
                ["version"] = "1.0.0",
                ["description"] = "OGC API – Features 1.0 and OGC API – Tiles 1.0 of a DroneDB Registry dataset"
            },
            ["servers"] = new JsonArray(new JsonObject { ["url"] = serverUrl }),
            ["tags"] = new JsonArray(Tag("Capabilities", "The API, its conformance and its collections"),
                Tag("Data", "The features of the collections"), Tag("Tiles", "The tiles of the collections")),
            ["paths"] = paths,
            ["components"] = new JsonObject
            {
                ["parameters"] = Parameters(),
                ["schemas"] = Schemas(),
                ["responses"] = new JsonObject
                {
                    ["exception"] = new JsonObject
                    {
                        ["description"] = "An error: an RFC 9457 problem with the OGC exception code",
                        ["content"] = new JsonObject
                        {
                            [OgcApiFeaturesConformance.ProblemMediaType] = new JsonObject { ["schema"] = Ref("exception") }
                        }
                    }
                }
            }
        }.ToJsonString();
    }

    private static JsonObject Tag(string name, string description) =>
        new() { ["name"] = name, ["description"] = description };

    private static JsonObject Ref(string schema) => new() { ["$ref"] = $"#/components/schemas/{schema}" };

    private static JsonObject Param(string name) => new() { ["$ref"] = $"#/components/parameters/{name}" };

    private static JsonObject Ok(string description, string mediaType, JsonObject schema) => new()
    {
        ["description"] = description,
        ["content"] = new JsonObject { [mediaType] = new JsonObject { ["schema"] = schema } }
    };

    private static JsonObject Tile() => new()
    {
        ["description"] = "The tile",
        ["content"] = new JsonObject
        {
            [MvtMediaType] = new JsonObject { ["schema"] = Binary() },
            ["image/png"] = new JsonObject { ["schema"] = Binary() }
        }
    };

    private static JsonObject Binary() => new() { ["type"] = "string", ["format"] = "binary" };

    // A GET operation; every one may fail with the error body (400 for a refused parameter, 401 and 403 for the access,
    // 404 for a collection, feature or tile matrix set that does not exist, 503 for a server that cannot serve now)
    private static JsonObject Get(string operationId, string tag, string summary, JsonObject ok,
        params JsonObject[] parameters)
    {
        var operation = new JsonObject
        {
            ["operationId"] = operationId,
            ["summary"] = summary,
            ["tags"] = new JsonArray(tag)
        };
        if (parameters.Length > 0)
            operation["parameters"] = new JsonArray(parameters.Cast<JsonNode>().ToArray());
        var responses = new JsonObject { ["200"] = ok };
        foreach (var status in ErrorStatuses)
            responses[status] = new JsonObject { ["$ref"] = "#/components/responses/exception" };
        operation["responses"] = responses;
        return new JsonObject { ["get"] = operation };
    }

    private static readonly string[] ErrorStatuses = ["400", "401", "403", "404", "503"];

    private static JsonObject Parameters() => new()
    {
        ["collectionId"] = PathParam("collectionId",
            "The id of a collection, from /collections: the path of the file and its layer (<path>:<layer>), URL-encoded",
            new JsonObject { ["type"] = "string" }),
        ["featureId"] = PathParam("featureId", "The id of a feature: its id in the GeoPackage of the layer",
            new JsonObject { ["type"] = "string" }),
        ["bbox"] = new JsonObject
        {
            ["name"] = "bbox",
            ["in"] = "query",
            ["required"] = false,
            ["description"] = "The features whose geometry intersects the box: minimum longitude, minimum latitude, " +
                              "maximum longitude, maximum latitude, in WGS 84 (CRS84). A box with heights (six " +
                              "numbers) is accepted and its heights are ignored: the features have none. A box " +
                              "that crosses the antimeridian (minimum longitude above the maximum) is refused: " +
                              "ask for its two halves",
            ["style"] = "form",
            ["explode"] = false,
            ["schema"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 4,
                ["maxItems"] = 6,
                ["items"] = new JsonObject { ["type"] = "number" }
            }
        },
        ["limit"] = QueryInteger("limit",
            "The number of features of a page; a larger value is served as the maximum",
            minimum: 1, maximum: OgcPaging.MaxCount, defaultValue: OgcPaging.DefaultCount),
        ["offset"] = QueryInteger("offset",
            "The position of the first feature of the page, from 0, among the features the request selects " +
            "(in the order of their id)",
            minimum: 0, maximum: null, defaultValue: 0),
        ["f"] = Format("The representation of the answer: the only one this operation serves", "json"),
        ["itemsFormat"] = Format("The representation of the answer: GeoJSON, as json or as geojson", "json", "geojson"),
        ["tileMatrixSet"] = PathParam("tileMatrixSet", "The tile matrix set",
            new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(OgcApiTilesConformance.WebMercatorQuad)
            }),
        ["z"] = PathParam("z", "The zoom level (the tile matrix)", Integer(0)),
        ["y"] = PathParam("y", "The row of the tile", Integer(0)),
        ["x"] = PathParam("x", "The column of the tile", Integer(0))
    };

    private static JsonObject Format(string description, params string[] values) => new()
    {
        ["name"] = OgcApiQueryAttribute.FormatParameter,
        ["in"] = "query",
        ["required"] = false,
        ["description"] = description,
        ["style"] = "form",
        ["explode"] = false,
        ["schema"] = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)).ToArray())
        }
    };

    private static JsonObject PathParam(string name, string description, JsonObject schema) => new()
    {
        ["name"] = name,
        ["in"] = "path",
        ["required"] = true,
        ["description"] = description,
        ["schema"] = schema
    };

    private static JsonObject QueryInteger(string name, string description, int minimum, int? maximum, int defaultValue)
    {
        var schema = Integer(minimum);
        if (maximum is { } max)
            schema["maximum"] = max;
        schema["default"] = defaultValue;
        return new JsonObject
        {
            ["name"] = name,
            ["in"] = "query",
            ["required"] = false,
            ["description"] = description,
            ["style"] = "form",
            ["explode"] = false,
            ["schema"] = schema
        };
    }

    private static JsonObject Integer(int minimum) => new() { ["type"] = "integer", ["minimum"] = minimum };

    private static JsonObject String() => new() { ["type"] = "string" };

    private static JsonObject ArrayOf(JsonObject items) => new() { ["type"] = "array", ["items"] = items };

    private static JsonObject Object(string[] required, JsonObject properties) => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)).ToArray()),
        ["properties"] = properties
    };

    private static JsonObject Schemas() => new()
    {
        ["link"] = Object(["href"], new JsonObject
        {
            ["href"] = String(),
            ["rel"] = String(),
            ["type"] = String(),
            ["title"] = String()
        }),
        ["landingPage"] = Object(["links"], new JsonObject
        {
            ["title"] = String(),
            ["description"] = String(),
            ["links"] = ArrayOf(Ref("link"))
        }),
        ["confClasses"] = Object(["conformsTo"], new JsonObject { ["conformsTo"] = ArrayOf(String()) }),
        ["collections"] = Object(["links", "collections"], new JsonObject
        {
            ["links"] = ArrayOf(Ref("link")),
            ["collections"] = ArrayOf(Ref("collectionInfo"))
        }),
        ["collectionInfo"] = Object(["id", "links"], new JsonObject
        {
            ["id"] = String(),
            ["title"] = String(),
            ["description"] = String(),
            ["itemType"] = String(),
            ["crs"] = ArrayOf(String()),
            ["extent"] = Ref("extent"),
            ["links"] = ArrayOf(Ref("link"))
        }),
        ["extent"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["spatial"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["bbox"] = ArrayOf(new JsonObject
                        {
                            ["type"] = "array",
                            ["minItems"] = 4,
                            ["maxItems"] = 6,
                            ["items"] = new JsonObject { ["type"] = "number" }
                        }),
                        ["crs"] = String()
                    }
                }
            }
        },
        ["featureCollectionGeoJSON"] = Object(["type", "features"], new JsonObject
        {
            ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("FeatureCollection") },
            ["features"] = ArrayOf(Ref("featureGeoJSON")),
            ["links"] = ArrayOf(Ref("link")),
            ["numberMatched"] = Integer(0),
            ["numberReturned"] = Integer(0)
        }),
        ["featureGeoJSON"] = Object(["type", "geometry", "properties"], new JsonObject
        {
            ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Feature") },
            ["id"] = new JsonObject
            {
                ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "integer" })
            },
            ["geometry"] = new JsonObject { ["type"] = "object", ["nullable"] = true },
            ["properties"] = new JsonObject { ["type"] = "object", ["nullable"] = true }
        }),
        ["tileSets"] = Object(["tilesets"], new JsonObject
        {
            ["tilesets"] = ArrayOf(Object(["tileMatrixSetURI", "links"], new JsonObject
            {
                ["tileMatrixSetURI"] = String(),
                ["links"] = ArrayOf(Ref("link"))
            }))
        }),
        ["exception"] = Object(["code"], new JsonObject
        {
            ["type"] = String(),
            ["title"] = String(),
            ["status"] = new JsonObject { ["type"] = "integer" },
            ["detail"] = String(),
            ["code"] = String(),
            ["locator"] = String()
        })
    };
}
