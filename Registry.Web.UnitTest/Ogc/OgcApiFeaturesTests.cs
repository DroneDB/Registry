using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Registry.Web.Services.Managers;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// OGC API – Features of a dataset can be read whole by QGIS and GDAL. The landing page links the definition of the API
/// (<c>service-desc</c>, without which QGIS opens no layer) and <c>/api</c> serves it, as the conformance class oas30 it
/// declares says; an items page has numberMatched, numberReturned and the links self, next (while features are left) and
/// prev, so a client that follows next reads every feature (GDAL read the first page and stopped). The page size is the
/// one of WFS: 1,000 when not given, at most 10,000. A limit, an offset or an id the API does not take is refused with
/// the OGC exception code (it was served as 10 features, from 0, or as an empty object).
/// </summary>
[TestFixture]
public class OgcApiFeaturesTests
{
    private const string Org = OgcContractWorld.Org;
    private const string Ds = OgcContractWorld.Ds;
    private const string Vector = "roads.fgb";
    private const string BaseUrl = "https://registry.test/orgs/org/ds/ds/ogcapi";
    private const string ItemsPath = "/orgs/org/ds/ds/ogcapi/collections/roads.fgb/items";

    private static OgcContractWorld VectorWorld() => new(null, [Vector]);

    private static OgcApiFeaturesManager Features(OgcContractWorld world) =>
        new(world.Dependencies, NullLogger<OgcApiFeaturesManager>.Instance);

    private static OgcApiController Controller(OgcContractWorld world, string path, string query)
    {
        world.Http.Request.Method = HttpMethods.Get;
        world.Http.Request.Path = path;
        world.Http.Request.QueryString = new QueryString(query);
        return new OgcApiController(Features(world), null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
    }

    private static async Task<JsonObject> ItemsAsync(OgcContractWorld world, string query)
    {
        var result = await Controller(world, ItemsPath, query).Items(Org, Ds, Vector, ct: CancellationToken.None);
        var content = result.ShouldBeOfType<ContentResult>();
        content.ContentType.ShouldBe("application/geo+json");
        return JsonNode.Parse(content.Content!)!.AsObject();
    }

    private static Dictionary<string, string> Links(JsonObject page) =>
        page["links"]!.AsArray().ToDictionary(l => (string)l!["rel"]!, l => (string)l!["href"]!);

    private static long[] Ids(JsonObject page) =>
        [.. page["features"]!.AsArray().Select(f => (long)f!["id"]!)];

    private static VectorQuery LastQuery(OgcContractWorld world) =>
        world.Wrapper.Invocations.Last(i => i.Method.Name == "QueryVector").Arguments[1].ShouldBeOfType<VectorQuery>();

    // ---- the landing page and the definition of the API ----

    [Test]
    public async Task Landing_LinksTheDefinitionOfTheApi()
    {
        var landing = await Features(VectorWorld()).GetLandingAsync(Org, Ds, BaseUrl);

        var serviceDesc = landing.Links.Where(l => l.Rel == "service-desc").ShouldHaveSingleItem();
        serviceDesc.Href.ShouldBe(BaseUrl + "/api");
        serviceDesc.Type.ShouldBe("application/vnd.oai.openapi+json;version=3.0");
    }

    [Test]
    public async Task Api_IsTheOpenApi30DefinitionOfTheDataset_WithTheOpenApiMediaType()
    {
        var world = VectorWorld();
        var result = await Controller(world, "/orgs/org/ds/ds/ogcapi/api", "").Api(Org, Ds, CancellationToken.None);

        var content = result.ShouldBeOfType<ContentResult>();
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(content.ContentType).ToString().Replace(" ", "")
            .ShouldBe("application/vnd.oai.openapi+json;version=3.0");
        var api = JsonNode.Parse(content.Content!)!.AsObject();
        ((string)api["openapi"]!).ShouldStartWith("3.0.");
        ((string)api["servers"]![0]!["url"]!).ShouldBe(BaseUrl);
    }

    [Test]
    public void Conformance_DeclaresOas30_WhichTheApiDefinitionBacks() =>
        new Registry.Web.Models.DTO.Ogc.OgcConformanceDto().ConformsTo
            .ShouldContain("http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30");

    // The routes of OgcApiController below /ogcapi, as the definition writes them ("" is "/", no route constraints)
    private static string[] ControllerPaths() =>
    [
        .. typeof(OgcApiController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Select(a => "/" + System.Text.RegularExpressions.Regex.Replace(a.Template ?? "", ":[^}]+}", "}"))
            .Order(StringComparer.Ordinal)
    ];

    [Test]
    public void Definition_DescribesExactlyTheEndpointsOfTheController()
    {
        var api = JsonNode.Parse(OgcApiDefinition.Build(BaseUrl, "t"))!.AsObject();

        api["paths"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ShouldBe(ControllerPaths());
        OgcApiDefinition.Paths.Order(StringComparer.Ordinal).ShouldBe(ControllerPaths());
    }

    [Test]
    public void Definition_IsAValidOpenApi30Document()
    {
        var api = JsonNode.Parse(OgcApiDefinition.Build(BaseUrl, "t"))!.AsObject();

        ((string)api["openapi"]!).ShouldBe("3.0.3");
        ((string)api["info"]!["title"]!).ShouldBe("t");
        ((string)api["info"]!["version"]!).ShouldNotBeNullOrEmpty();

        // Every reference resolves inside the document
        var refs = Descendants(api).OfType<JsonObject>().Where(o => o.ContainsKey("$ref"))
            .Select(o => (string)o["$ref"]!).Distinct().ToList();
        refs.ShouldNotBeEmpty();
        foreach (var reference in refs)
        {
            reference.ShouldStartWith("#/components/");
            JsonNode? node = api;
            foreach (var part in reference[2..].Split('/'))
                node = node?[part];
            node.ShouldNotBeNull($"{reference} resolves");
        }

        // A reference has no siblings (OpenAPI 3.0), every operation has an id of its own and a 200, every parameter of
        // a path template is declared as a required path parameter
        Descendants(api).OfType<JsonObject>().Where(o => o.ContainsKey("$ref")).ShouldAllBe(o => o.Count == 1);
        var operations = api["paths"]!.AsObject().Select(p => (Path: p.Key, Get: p.Value!["get"]!.AsObject())).ToList();
        operations.Select(o => (string)o.Get["operationId"]!).ShouldBeUnique();
        foreach (var (path, get) in operations)
        {
            get["responses"]!["200"].ShouldNotBeNull();
            var pathParameters = (get["parameters"]?.AsArray() ?? [])
                .Select(p => Resolve(api, p!))
                .Where(p => (string)p["in"]! == "path")
                .ToList();
            pathParameters.ShouldAllBe(p => (bool)p["required"]!);
            var declared = pathParameters.Select(p => (string)p["name"]!);
            var inTemplate = System.Text.RegularExpressions.Regex.Matches(path, "{([^}]+)}").Select(m => m.Groups[1].Value);
            declared.Order(StringComparer.Ordinal).ShouldBe(inTemplate.Order(StringComparer.Ordinal), path);
        }
    }

    [Test]
    public void Definition_HasThePageSizeOfTheItems_TheOneTheServerApplies()
    {
        var api = JsonNode.Parse(OgcApiDefinition.Build(BaseUrl, "t"))!.AsObject();

        // QGIS and GDAL read the default and the maximum of limit here
        var limit = api["components"]!["parameters"]!["limit"]!["schema"]!;
        ((int)limit["default"]!).ShouldBe(1000);
        ((int)limit["maximum"]!).ShouldBe(10000);
        ((int)limit["minimum"]!).ShouldBe(1);
        var items = api["paths"]!["/collections/{collectionId}/items"]!["get"]!["parameters"]!.AsArray()
            .Select(p => (string)p!["$ref"]!);
        items.ShouldBe(["#/components/parameters/collectionId", "#/components/parameters/bbox",
            "#/components/parameters/limit", "#/components/parameters/offset", "#/components/parameters/itemsFormat"]);
    }

    private static JsonObject Resolve(JsonObject api, JsonNode parameter)
    {
        if (parameter["$ref"] is { } reference)
        {
            JsonNode? node = api;
            foreach (var part in ((string)reference!)[2..].Split('/'))
                node = node?[part];
            return node!.AsObject();
        }
        return parameter.AsObject();
    }

    private static IEnumerable<JsonNode> Descendants(JsonNode node)
    {
        yield return node;
        var children = node switch
        {
            JsonObject o => o.Select(p => p.Value),
            JsonArray a => a.AsEnumerable(),
            _ => []
        };
        foreach (var child in children.Where(c => c != null))
            foreach (var d in Descendants(child!))
                yield return d;
    }

    // ---- the pages of the items ----

    [Test]
    public async Task Items_WithoutALimit_IsAPageOf1000_WithItsNumbersAndLinks()
    {
        var world = VectorWorld();

        var page = await ItemsAsync(world, "");

        LastQuery(world).MaxFeatures.ShouldBe(1000);
        LastQuery(world).StartIndex.ShouldBe(0);
        ((string)page["type"]!).ShouldBe("FeatureCollection");
        ((long)page["numberMatched"]!).ShouldBe(OgcContractWorld.VectorFeatureCount);
        ((long)page["numberReturned"]!).ShouldBe(OgcContractWorld.VectorFeatureCount);
        Ids(page).ShouldBe(Enumerable.Range(1, OgcContractWorld.VectorFeatureCount).Select(i => (long)i));
        // One page holds them all: the link to itself, none to another page
        Links(page).Keys.ShouldBe(["self"]);
        Links(page)["self"].ShouldBe("https://registry.test" + ItemsPath + "?offset=0&limit=1000");
        page["links"]![0]!["type"]!.GetValue<string>().ShouldBe("application/geo+json");
    }

    // The standard allows a box with heights; the features have none, so the heights are read and ignored
    [Test]
    public async Task Items_WithABboxOfSixNumbers_SelectsByItsLongitudesAndLatitudes()
    {
        var world = VectorWorld();

        await ItemsAsync(world, "?bbox=10,40,-5,11,41,900");

        LastQuery(world).Bbox.ShouldBe([10.0, 40, 11, 41]);
        LastQuery(world).BboxSrs.ShouldBe("EPSG:4326");
    }

    [Test]
    public async Task Items_WithABboxOverTheAntimeridian_IsRefusedNamingBbox_AndNothingIsQueried()
    {
        var world = VectorWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => ItemsAsync(world, "?bbox=170,-10,-170,10"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("bbox");
        ex.Message.ShouldContain("170,-10,180,10 and -180,-10,-170,10");
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name == "QueryVector");
    }

    [Test]
    public async Task Items_FollowingNext_ReadsEveryFeatureOnce()
    {
        var world = VectorWorld();
        var read = new List<long>();
        var query = "?limit=7";
        var pages = 0;
        while (true)
        {
            var page = await ItemsAsync(world, query);
            pages++;
            var ids = Ids(page);
            ((long)page["numberReturned"]!).ShouldBe(ids.Length);
            ((long)page["numberMatched"]!).ShouldBe(OgcContractWorld.VectorFeatureCount);
            read.AddRange(ids);
            if (!Links(page).TryGetValue("next", out var next))
                break;
            ids.Length.ShouldBe(7, "every page but the last is full");
            query = new Uri(next).Query;
        }

        pages.ShouldBe(4);
        read.ShouldBe(Enumerable.Range(1, OgcContractWorld.VectorFeatureCount).Select(i => (long)i));
    }

    [Test]
    public async Task Items_APageInTheMiddle_LinksTheNextAndThePreviousPage_KeepingTheOtherParameters()
    {
        var page = await ItemsAsync(VectorWorld(), "?limit=5&offset=10&bbox=10,40,11,41");

        var links = Links(page);
        links["self"].ShouldBe("https://registry.test" + ItemsPath + "?bbox=10,40,11,41&offset=10&limit=5");
        links["next"].ShouldBe("https://registry.test" + ItemsPath + "?bbox=10,40,11,41&offset=15&limit=5");
        links["prev"].ShouldBe("https://registry.test" + ItemsPath + "?bbox=10,40,11,41&offset=5&limit=5");
        Ids(page).ShouldBe([11L, 12, 13, 14, 15]);
    }

    [Test]
    public async Task Items_ThePagePastTheLast_IsEmpty_AndItsPreviousIsTheLastPageWithFeatures()
    {
        var page = await ItemsAsync(VectorWorld(), "?limit=10&offset=100");

        ((long)page["numberReturned"]!).ShouldBe(0);
        Ids(page).ShouldBeEmpty();
        Links(page).ShouldNotContainKey("next");
        Links(page)["prev"].ShouldEndWith("?offset=15&limit=10");
    }

    [Test]
    public async Task Items_ALimitAboveTheMaximum_IsServedAsTheMaximum()
    {
        var world = VectorWorld();

        await ItemsAsync(world, "?limit=50000");

        LastQuery(world).MaxFeatures.ShouldBe(10000);
    }

    [TestCase("limit", "0", "limit '0' is not a positive integer")]
    [TestCase("limit", "-1", "limit '-1' is not a positive integer")]
    [TestCase("limit", "abc", "limit 'abc' is not a positive integer")]
    [TestCase("limit", "1.5", "limit '1.5' is not a positive integer")]
    [TestCase("limit", "", "Parameter 'limit' has an empty value")]
    [TestCase("offset", "-1", "offset '-1' is not a non-negative integer")]
    [TestCase("offset", "x", "offset 'x' is not a non-negative integer")]
    [TestCase("offset", " ", "Parameter 'offset' has an empty value")]
    public async Task Items_AValueTheParameterDoesNotTake_IsInvalidParameterValue(string key, string value,
        string message)
    {
        var world = VectorWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            ItemsAsync(world, $"?{key}={Uri.EscapeDataString(value)}"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(key);
        ex.Message.ShouldBe(message);
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name == "QueryVector");
    }

    [Test]
    public void ItemsPage_KeepsTheFeaturesOfDroneDb_AndAddsTheMembers()
    {
        var page = OgcApiItemsPage.Write("  {\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"id\":3," +
            "\"properties\":{\"a\":[1,{\"b\":2}]},\"geometry\":null},{\"type\":\"Feature\",\"id\":4,\"properties\":{}," +
            "\"geometry\":null}]}", 9, "s", new OgcPageLinks("n", null));

        var json = JsonNode.Parse(page)!.AsObject();
        ((long)json["numberMatched"]!).ShouldBe(9);
        ((long)json["numberReturned"]!).ShouldBe(2);
        Links(json).ShouldBe(new Dictionary<string, string> { ["self"] = "s", ["next"] = "n" });
        Ids(json).ShouldBe([3L, 4]);
        json["features"]![0]!["properties"]!["a"]![1]!["b"]!.GetValue<int>().ShouldBe(2);
    }

    [Test]
    public void ItemsPage_OfTextThatIsNotAFeatureCollection_IsAServerError() =>
        Should.Throw<InvalidOperationException>(() => OgcApiItemsPage.Write("[]", 0, "s", OgcPageLinks.None));

    // ---- what does not exist is a 404 ----

    [TestCase("not-a-fid")]
    [TestCase("99")]
    public async Task Item_ThatTheCollectionDoesNotHave_IsNotFound(string featureId)
    {
        var ex = await Should.ThrowAsync<OgcException>(() =>
            Features(VectorWorld()).GetItemAsync(Org, Ds, Vector, featureId));

        ex.Code.ShouldBe("NotFound");
        ex.HttpStatusCode.ShouldBe(404);
        ex.Locator.ShouldBe("featureId");
    }

    [Test]
    public async Task Item_ReadsTheFeatureOfItsId()
    {
        var world = VectorWorld();

        var item = JsonNode.Parse(await Features(world).GetItemAsync(Org, Ds, Vector, "4"))!;

        ((long)item["id"]!).ShouldBe(4);
        world.Wrapper.Verify(w => w.QueryVector(It.IsAny<string>(),
            It.Is<VectorQuery>(q => q.Fids != null && q.Fids.Count == 1 && q.Fids[0] == 4 && q.MaxFeatures == 1)));
    }

    [Test]
    public async Task Collection_ThatTheDatasetDoesNotHave_IsNotFound()
    {
        var ex = await Should.ThrowAsync<OgcException>(() =>
            Features(VectorWorld()).GetCollectionAsync(Org, Ds, "nothing.shp", BaseUrl));

        ex.Code.ShouldBe("NotFound");
        ex.HttpStatusCode.ShouldBe(404);
        ex.Locator.ShouldBe("collectionId");
    }
}
