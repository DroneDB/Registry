using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Photogrammetry;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The preview of a photogrammetry run through HTTP on <see cref="RegistryWebFactory"/>, with libddb replaced by a mock:
/// who may ask (who may run it: a reader gets 403), what is refused and the shape of the answer.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PhotogrammetryPreviewHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class PhotogrammetryPreviewHttpTests : IDisposable
{
    private const string Owner = "photo-owner";
    private const string Reader = "photo-reader";
    private const string Org = "photo-org";
    private const string Ds = "survey";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private EntrySummary[] _entries = [];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        // A node that takes one image, so the cap shows
        _factory = new RegistryWebFactory(new Dictionary<string, string>
        {
            ["AppSettings:ProcessingPlatform:NodeOdx:0:Id"] = "n1",
            ["AppSettings:ProcessingPlatform:NodeOdx:0:Url"] = "http://localhost:3000",
            ["AppSettings:ProcessingPlatform:NodeOdx:0:MaxImages"] = "1"
        });
        // A public dataset, so that the reader may read it
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns($$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}""");
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>()))
            .Returns((string _, EntryQuery _) => [.. _entries]);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        await _factory.CreateUserAsync(Reader);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: true);
        Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();
    }

    [SetUp]
    public void SetUp() =>
        _entries =
        [
            Entry("images", EntryType.Directory), Entry("images/a.jpg", EntryType.GeoImage),
            Entry("Out", EntryType.Directory), Entry("Out/odm_dem", EntryType.Directory),
            Entry("Out/odm_dem/dsm.tif", EntryType.GeoRaster), Entry("inner", EntryType.DroneDB),
            Entry("a.json", EntryType.Generic)
        ];

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private static EntrySummary Entry(string path, EntryType type) =>
        new() { Path = path, Type = type, Size = type == EntryType.Directory ? 0 : 100 };

    // user null: nobody is signed in
    private async Task<(int Status, string Body)> PostAsync(string body, string? user = Owner,
        string endpoint = "/photogrammetry/preview")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{Ds}/tasks{endpoint}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (user != null)
            request.AsUser(user);
        using var response = await _client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestCase(Reader, 403)]
    [TestCase(null, 401)]
    public async Task WhoMayNotRunIt_IsRefused(string? user, int expected)
    {
        (await PostAsync("""{"paths":[""]}""", user)).Status.ShouldBe(expected);
    }

    [Test]
    public async Task ADisabledTool_IsRefused_AsTheSubmitIs()
    {
        var tools = _factory.Services.GetRequiredService<IOptions<ProcessingPlatformSettings>>().Value.Tools;
        tools[HeavyToolIds.Photogrammetry] = new HeavyToolConfig
        {
            Availability = HeavyToolAvailability.Disabled, DisabledMessage = "Not in your plan."
        };
        try
        {
            var preview = await PostAsync("""{"paths":[""]}""");
            var submit = await PostAsync("""{"toolId":"photogrammetry","params":{"paths":[""]}}""", endpoint: "");

            foreach (var (status, body) in new[] { preview, submit })
            {
                status.ShouldBe(403, body);
                body.ShouldContain("Not in your plan.");
            }
        }
        finally
        {
            tools.Remove(HeavyToolIds.Photogrammetry);
        }
    }

    [TestCase("""{"paths":"images"}""")]
    [TestCase("""{"paths":[]}""")]
    [TestCase("""{"exclude":["images"]}""")]
    [TestCase("""{"paths":["gone"]}""")]
    [TestCase("""{"paths":[""],"folder":"gone"}""")]
    public async Task AMalformedRequest_Is400(string body)
    {
        var (status, answer) = await PostAsync(body);

        status.ShouldBe(400, answer);
    }

    [Test]
    public async Task ThePreview_OfTheRoot_ListsItsContent_WithTheDefaultsLeftOut()
    {
        var (status, body) = await PostAsync("""{"paths":[""],"exclude":null,"folder":null}""");

        status.ShouldBe(200, body);
        JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(
            """
            {"paths":[""],"exclude":["Out"],"folder":null,"items":[
              {"path":"images","name":"images","type":"folder","files":1,"images":1,"size":100,"state":"included","hasChildren":true,
               "reason":null},
              {"path":"Out","name":"Out","type":"folder","files":1,"images":1,"size":100,"state":"excluded","hasChildren":true,
               "reason":{"code":"earlier-results","text":"Results of an earlier run"}},
              {"path":"inner","name":"inner","type":"dataset","files":0,"images":0,"size":0,"state":"not-sent","hasChildren":false,
               "reason":{"code":"nested-dataset","text":"A dataset inside this one is not sent"}},
              {"path":"a.json","name":"a.json","type":"file","files":1,"images":0,"size":100,"state":"included","hasChildren":false,
               "reason":null}],
             "moreItems":0,"totals":{"files":2,"images":1,"size":200},"maxImages":1,
             "warnings":[{"code":"one-image","text":"Only one image found in the source. The run will probably fail."}]}
            """)).ShouldBeTrue(body);
    }

    [Test]
    public async Task AFolderOfTheSelection_IsListed_AndAnEmptyExclusionKeepsEverything()
    {
        var (status, body) = await PostAsync("""{"paths":[""],"exclude":[],"folder":"Out"}""");

        status.ShouldBe(200, body);
        var answer = JsonNode.Parse(body)!;
        answer["items"]!.AsArray().Select(i => (string?)i!["path"]).ShouldBe(["Out/odm_dem"]);
        ((string?)answer["items"]![0]!["state"]).ShouldBe("included");
        ((int)answer["totals"]!["files"]!).ShouldBe(3);
        answer["warnings"]!.AsArray().Select(w => (string?)w!["code"]).ShouldBe(["too-many-images"]);
    }

    [Test]
    public async Task ALevelOfMoreItemsThanAnAnswerHas_KeepsThoseWithAReason_InTheOrderOfTheList()
    {
        var photos = Enumerable.Range(0, PhotogrammetryPreviewService.MaxItems).Select(i => $"p{i:000}.jpg").ToArray();
        _entries =
        [
            Entry("zz-notes.txt", EntryType.Generic), .. photos.Select(p => Entry(p, EntryType.GeoImage)),
            Entry("more", EntryType.Directory)
        ];

        var (status, body) = await PostAsync("""{"paths":[""]}""");

        status.ShouldBe(200, body);
        var answer = JsonNode.Parse(body)!;
        answer["items"]!.AsArray().Select(i => (string?)i!["path"])
            .ShouldBe(["more", .. photos.SkipLast(2), "zz-notes.txt"]);
        ((int)answer["moreItems"]!).ShouldBe(2);
        ((int)answer["totals"]!["files"]!).ShouldBe(photos.Length);
    }
}
