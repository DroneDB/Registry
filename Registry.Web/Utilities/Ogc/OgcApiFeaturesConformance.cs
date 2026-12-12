using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// OGC API – Features 1.0 (OGC 17-069r4) as the <c>/ogcapi</c> endpoints of a dataset serve it: the conformance classes
/// they declare, the media types, the paging parameters and the one error body of every refusal there.
/// </summary>
public static class OgcApiFeaturesConformance
{
    /// <summary>The conformance classes of <c>/ogcapi/conformance</c>. <c>oas30</c> holds because <c>/ogcapi/api</c>
    /// serves the OpenAPI 3.0 definition of the API (<see cref="OgcApiDefinition"/>), which the landing page links as
    /// <c>service-desc</c>.</summary>
    public static readonly IReadOnlyList<string> ConformsTo =
    [
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30",
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
        "http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/core",
        "http://www.opengis.net/spec/ogcapi-tiles-1/1.0/conf/geodata-tilesets"
    ];

    /// <summary>The media type of the API definition (OGC 17-069r4 §7.2.4, the <c>service-desc</c> link).</summary>
    public const string OpenApiMediaType = "application/vnd.oai.openapi+json;version=3.0";

    /// <summary>The media type of the features.</summary>
    public const string GeoJsonMediaType = "application/geo+json";

    /// <summary>The media type of an error: an RFC 9457 problem.</summary>
    public const string ProblemMediaType = "application/problem+json";

    /// <summary>The paging parameters of the items of a collection: a page URL sets <c>offset</c> and <c>limit</c>
    /// (<see cref="OgcPaging"/>, the rule WFS pages by).</summary>
    public static readonly OgcPagingKeys Paging = new("offset", "limit");

    /// <summary>A collection the dataset does not have (or that is not one of features where features are asked): a
    /// 404, as OGC 17-069r4 requires for a resource that does not exist.</summary>
    public static OgcException UnknownCollection(string collectionId) =>
        new("NotFound", $"Unknown collection '{collectionId}'", 404, "collectionId");

    /// <summary>
    /// The body of an error of the API: an RFC 9457 problem (<c>type</c>, <c>title</c>, <c>status</c>, <c>detail</c>),
    /// with the OGC exception <c>code</c> (the member the exception schema of OGC 17-069r4 requires) and, for a refused
    /// parameter, its name as <c>locator</c>.
    /// </summary>
    public static string Problem(int status, string code, string message, string? locator)
    {
        var problem = new JsonObject
        {
            ["type"] = "about:blank",
            ["title"] = ReasonPhrases.GetReasonPhrase(status),
            ["status"] = status,
            ["detail"] = message,
            ["code"] = code
        };
        if (!string.IsNullOrEmpty(locator))
            problem["locator"] = locator;
        return problem.ToJsonString();
    }
}
