using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// Every error of OGC API – Features and Tiles, through the whole pipeline (<see cref="RegistryWebFactory"/>), is one JSON
/// problem with the OGC exception code: a refused access (it was an OWS XML report), a value of limit or offset the API
/// does not take (they were a ProblemDetails "One or more validation errors occurred", or served as 10 features from 0),
/// a collection that does not exist (it was a ProblemDetails 404). The definition of the API is served at /api.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Baseline)]
public sealed class OgcApiErrorsHttpTests : IDisposable
{
    private const string Owner = "ogcapi-errors-owner";
    private const string Org = "ogcapi-errors-org";
    private const string Ds = "ogcapi-errors-ds";
    private const string OgcApi = "/orgs/" + Org + "/ds/" + Ds + "/ogcapi";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new Registry.Ports.DroneDB.DdbException("Key not found"));
        // An empty dataset: no layer, so no collection
        _factory.DdbWrapper.Setup(d => d.ListEntries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(HttpResponseMessage Response, string Body)> GetAsync(string url, bool owner = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (owner)
            request.AsUser(Owner);
        var response = await _client.SendAsync(request);
        return (response, await response.Content.ReadAsStringAsync());
    }

    private static JsonObject ShouldBeOgcApiProblem(HttpResponseMessage response, string body, int status, string code)
    {
        ((int)response.StatusCode).ShouldBe(status, body);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = JsonNode.Parse(body)!.AsObject();
        ((int)problem["status"]!).ShouldBe(status);
        ((string)problem["code"]!).ShouldBe(code);
        ((string)problem["title"]!).ShouldNotBeNullOrWhiteSpace();
        ((string)problem["detail"]!).ShouldNotBeNullOrWhiteSpace();
        problem.ContainsKey("errors").ShouldBeFalse("not the validation problem of the API");
        return problem;
    }

    [TestCase("")]
    [TestCase("/collections")]
    [TestCase("/api")]
    public async Task AnonymousOnAPrivateDataset_IsTheNotSignedInProblemWithTheBasicChallenge(string path)
    {
        var (response, body) = await GetAsync(OgcApi + path, owner: false);

        var problem = ShouldBeOgcApiProblem(response, body, 401, "AuthenticationFailed");
        ((string)problem["detail"]!).ShouldBe("Not signed in");
        response.Headers.WwwAuthenticate.Select(h => h.Scheme).ShouldBe(["Basic"]);
    }

    [TestCase("limit=abc", "limit")]
    [TestCase("limit=0", "limit")]
    [TestCase("limit=-1", "limit")]
    [TestCase("limit=", "limit")]
    [TestCase("offset=-1", "offset")]
    [TestCase("offset=1.5", "offset")]
    [TestCase("offset=", "offset")]
    public async Task ALimitOrOffsetTheApiDoesNotTake_IsInvalidParameterValue(string query, string locator)
    {
        var (response, body) = await GetAsync(OgcApi + "/collections/roads.fgb/items?" + query);

        var problem = ShouldBeOgcApiProblem(response, body, 400, "InvalidParameterValue");
        ((string)problem["locator"]!).ShouldBe(locator);
    }

    // OGC API - Features Part 1, /req/core/query-param-unknown: a parameter the operation does not take is a 400
    [TestCase("", "limt=5", "limt")]
    [TestCase("/api", "x=1", "x")]
    [TestCase("/conformance", "limit=5", "limit")]
    [TestCase("/collections", "bbox=1,2,3,4", "bbox")]
    [TestCase("/collections/roads.fgb", "offset=1", "offset")]
    [TestCase("/collections/roads.fgb/items", "limt=5", "limt")]
    [TestCase("/collections/roads.fgb/items", "limit=5&filter=x", "filter")]
    [TestCase("/collections/roads.fgb/items/1", "bbox=1,2,3,4", "bbox")]
    [TestCase("/collections/roads.fgb/tiles", "a=b", "a")]
    [TestCase("/collections/roads.fgb/tiles/WebMercatorQuad/0/0/0", "f=json", "f")]
    public async Task AParameterTheOperationDoesNotTake_IsInvalidParameterValueNamingIt(string path, string query, string locator)
    {
        var (response, body) = await GetAsync(OgcApi + path + "?" + query);

        var problem = ShouldBeOgcApiProblem(response, body, 400, "InvalidParameterValue");
        ((string)problem["locator"]!).ShouldBe(locator);
        ((string)problem["detail"]!).ShouldContain($"Unknown query parameter '{locator}'");
    }

    // The parameters the definition declares pass the check (the collection is the 404 that follows)
    [TestCase("/collections/nothing.fgb/items", "bbox=1,2,3,4&limit=5&offset=0&f=json")]
    [TestCase("/collections/nothing.fgb/items", "BBOX=1,2,3,4&F=geojson")]
    [TestCase("/collections/nothing.fgb/items", "bbox=1,2,3,4,5,6")]
    [TestCase("/collections/nothing.fgb/items/1", "f=json")]
    [TestCase("/collections/nothing.fgb", "f=json")]
    public async Task TheParametersOfTheDefinition_AreNotRefusedAsUnknown(string path, string query)
    {
        var (response, body) = await GetAsync(OgcApi + path + "?" + query);

        ShouldBeOgcApiProblem(response, body, 404, "NotFound");
    }

    [TestCase("/collections", "f=json")]
    [TestCase("", "f=json")]
    [TestCase("/api", "f=json")]
    public async Task TheFormatJson_IsServed(string path, string query)
    {
        var (response, _) = await GetAsync(OgcApi + path + "?" + query);

        ((int)response.StatusCode).ShouldBe(200);
    }

    [TestCase("/collections", "f=xml")]
    [TestCase("/collections/roads.fgb/items", "f=html")]
    [TestCase("/collections/roads.fgb/items", "f=")]
    public async Task AFormatThatIsNotServed_IsInvalidParameterValueNamingF(string path, string query)
    {
        var (response, body) = await GetAsync(OgcApi + path + "?" + query);

        var problem = ShouldBeOgcApiProblem(response, body, 400, "InvalidParameterValue");
        ((string)problem["locator"]!).ShouldBe("f");
    }

    // The bbox of the items: its refusals name bbox (the parameter as the API writes it)
    [TestCase("bbox=1,2,3", "4 or 6")]
    [TestCase("bbox=1,2,3,4,5", "4 or 6")]
    [TestCase("bbox=a,2,3,4", "not a finite number")]
    [TestCase("bbox=3,5,1,4,2,6", "minimum must be below its maximum")]
    [TestCase("bbox=170,-10,-170,10", "crosses the antimeridian")]
    [TestCase("bbox=", "empty value")]
    public async Task ABboxThatIsRefused_NamesBbox(string query, string reason)
    {
        var (response, body) = await GetAsync(OgcApi + "/collections/roads.fgb/items?" + query);

        var problem = ShouldBeOgcApiProblem(response, body, 400, "InvalidParameterValue");
        ((string)problem["locator"]!).ShouldBe("bbox");
        ((string)problem["detail"]!).ShouldContain(reason);
    }

    // A null is no string: a link without a title, a collection without a description or an extent has no member
    [Test]
    public async Task TheLandingPage_HasNoNullMember()
    {
        var (_, body) = await GetAsync(OgcApi);

        Nulls(JsonNode.Parse(body)!).ShouldBeEmpty();
    }

    private static IEnumerable<string> Nulls(JsonNode? node, string path = "$") => node switch
    {
        null => [path],
        JsonObject o => o.SelectMany(p => Nulls(p.Value, path + "." + p.Key)),
        JsonArray a => a.SelectMany((item, i) => Nulls(item, $"{path}[{i}]")),
        _ => []
    };

    [TestCase("/collections/nothing.fgb")]
    [TestCase("/collections/nothing.fgb/items")]
    [TestCase("/collections/nothing.fgb/items/1")]
    [TestCase("/collections/nothing.fgb/tiles")]
    public async Task ACollectionThatDoesNotExist_IsNotFound(string path)
    {
        var (response, body) = await GetAsync(OgcApi + path);

        var problem = ShouldBeOgcApiProblem(response, body, 404, "NotFound");
        ((string)problem["locator"]!).ShouldBe("collectionId");
    }

    [Test]
    public async Task TheDefinitionOfTheApi_IsServedWithTheOpenApiMediaType()
    {
        var (response, body) = await GetAsync(OgcApi + "/api");

        ((int)response.StatusCode).ShouldBe(200);
        response.Content.Headers.ContentType!.ToString().Replace(" ", "", StringComparison.Ordinal)
            .ShouldStartWith("application/vnd.oai.openapi+json;version=3.0");
        var api = JsonNode.Parse(body)!.AsObject();
        ((string)api["servers"]![0]!["url"]!).ShouldBe("http://localhost" + OgcApi);
    }

    [Test]
    public async Task TheLandingPage_LinksTheDefinitionOfTheApi()
    {
        var (response, body) = await GetAsync(OgcApi);

        ((int)response.StatusCode).ShouldBe(200);
        var links = JsonNode.Parse(body)!["links"]!.AsArray();
        var serviceDesc = links.Single(l => (string)l!["rel"]! == "service-desc")!;
        ((string)serviceDesc["href"]!).ShouldBe("http://localhost" + OgcApi + "/api");
        ((string)serviceDesc["type"]!).ShouldBe("application/vnd.oai.openapi+json;version=3.0");
        // The definition the link names answers
        ((int)(await GetAsync(OgcApi + "/api")).Response.StatusCode).ShouldBe(200);
    }
}
