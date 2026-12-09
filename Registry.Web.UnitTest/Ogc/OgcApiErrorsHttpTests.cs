using System;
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
