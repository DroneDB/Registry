using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The preview and suggestions endpoints of the coordinate system of GeoTIFF files through HTTP on
/// <see cref="RegistryWebFactory"/>, with libddb replaced by a mock: who may ask (an editor of the dataset: a reader gets
/// 403), what a request must look like before libddb is asked (the files and the coordinate system: 400, a file that is
/// not indexed: 404, the size of the body: 413) and that the JSON of libddb is the answer, as it is.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~RasterCrsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RasterCrsHttpTests : IDisposable
{
    private const string Owner = "crs-owner";
    private const string Outsider = "crs-outsider";
    private const string Org = "crs-org";
    private const string PrivateDs = "private-ds";
    private const string PublicDs = "public-ds";

    private const string PreviewJson = """{"requested":{"kind":"projected","name":"NZTM","epsg":2193},"files":[{"path":"a.tif","placeable":true}]}""";
    private const string SuggestionsJson = """{"files":[{"path":"a.tif","suggestions":[{"crs":"EPSG:2193","evidence":[]}]}]}""";

    private static readonly string[] OneFile = ["ortho/a.tif"];
    private static readonly string[] TwoFiles = ["ortho/a.tif", "ortho/c.cog"];

    private readonly ConcurrentDictionary<string, byte> _publicRefs = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        // A dataset is private unless its reference is one of the public ones (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns((string path, string _, string? _) => _publicRefs.Keys.Any(path.Contains)
                ? $$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}"""
                : throw new DdbException("Key not found"));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        await _factory.CreateUserAsync(Outsider);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        Seed.Dataset(context, org, PrivateDs);
        _publicRefs[Seed.Dataset(context, org, PublicDs).InternalRef.ToString()] = 0;
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [SetUp]
    public void SetUp()
    {
        _factory.DdbWrapper.Invocations.Clear();
        // The entries of the dataset: a raster, an image and a photo with a position; any other path is not indexed
        SetUpEntries();
        _factory.DdbWrapper.Setup(d => d.PreviewRasterCrs(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string?>()))
            .Returns(PreviewJson);
        _factory.DdbWrapper.Setup(d => d.SuggestRasterCrs(It.IsAny<string>(), It.IsAny<string[]>()))
            .Returns(SuggestionsJson);
    }

    private void SetUpEntries()
    {
        _factory.DdbWrapper.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string path) => path switch
            {
                "ortho/a.tif" or "ortho/b.TIF" or "a.tif" => new Registry.Ports.DroneDB.Entry { Path = path, Type = EntryType.GeoRaster },
                "ortho/plain.tiff" or "ortho/c.cog" => new Registry.Ports.DroneDB.Entry { Path = path, Type = EntryType.Image },
                "ortho/photo.tif" => new Registry.Ports.DroneDB.Entry { Path = path, Type = EntryType.GeoImage },
                "ortho/world.jp2" => new Registry.Ports.DroneDB.Entry { Path = path, Type = EntryType.GeoRaster },
                _ => null
            });
    }

    private async Task<(int Status, string Body, string? ContentType)> PostAsync(string what, string body,
        string? user = Owner, string ds = PrivateDs)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{ds}/raster-crs/{what}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (user != null)
            request.AsUser(user);
        using var response = await _client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Content.Headers.ContentType?.MediaType);
    }

    private static string Body(object?[] paths, string? crs = null) =>
        new JsonObject
        {
            ["paths"] = new JsonArray(paths.Select(p => (JsonNode?)(p as string)).ToArray()),
            ["crs"] = crs
        }.ToJsonString();

    private void NeverAsked()
    {
        _factory.DdbWrapper.Verify(d => d.PreviewRasterCrs(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string?>()),
            Times.Never);
        _factory.DdbWrapper.Verify(d => d.SuggestRasterCrs(It.IsAny<string>(), It.IsAny<string[]>()), Times.Never);
    }

    #region Answer

    [Test]
    public async Task ThePreview_IsTheJsonOfLibddb_AsItIs_ForTheNormalizedFilesAndTheText()
    {
        string[]? sentPaths = null;
        string? sentCrs = null;
        _factory.DdbWrapper.Setup(d => d.PreviewRasterCrs(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<string?>()))
            .Callback<string, string[], string?>((_, p, c) => (sentPaths, sentCrs) = (p, c))
            .Returns(PreviewJson);

        var (status, body, type) = await PostAsync("preview", Body(["./ortho/a.tif", "ortho/plain.tiff", "ortho/b.TIF"], "EPSG:2193"));

        status.ShouldBe(200, body);
        type.ShouldBe("application/json");
        body.ShouldBe(PreviewJson);
        sentPaths.ShouldBe(["ortho/a.tif", "ortho/plain.tiff", "ortho/b.TIF"]);
        sentCrs.ShouldBe("EPSG:2193");
    }

    [Test]
    public async Task ThePreviewWithoutACoordinateSystem_AsksLibddbForTheCurrentOnes()
    {
        var (status, _, _) = await PostAsync("preview", Body(["ortho/a.tif"]));

        status.ShouldBe(200);
        _factory.DdbWrapper.Verify(d => d.PreviewRasterCrs(It.IsAny<string>(), OneFile, null), Times.Once);
    }

    [Test]
    public async Task TheSuggestions_AreTheJsonOfLibddb_AsItIs()
    {
        var (status, body, type) = await PostAsync("suggestions", Body(["ortho/a.tif", "ortho/c.cog"]));

        status.ShouldBe(200, body);
        type.ShouldBe("application/json");
        body.ShouldBe(SuggestionsJson);
        _factory.DdbWrapper.Verify(d => d.SuggestRasterCrs(It.IsAny<string>(), TwoFiles),
            Times.Once);
    }

    [Test]
    public async Task AFileOfTheDataset_NamedInAnyLetterCaseOfItsExtension_IsEligible()
    {
        (await PostAsync("preview", Body(["ortho/b.TIF"], "EPSG:2193"))).Status.ShouldBe(200);
    }

    #endregion

    #region Refused before libddb

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task AFileThatIsNoGeoTiffRasterOrImage_Is400(string what)
    {
        (await PostAsync(what, Body(["ortho/world.jp2"]))).Status.ShouldBe(400);
        (await PostAsync(what, Body(["ortho/photo.tif"]))).Status.ShouldBe(400);
        NeverAsked();
    }

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task AFileThatIsNotIndexed_Is404(string what)
    {
        (await PostAsync(what, Body(["ortho/a.tif", "ortho/missing.tif"]))).Status.ShouldBe(404);
        NeverAsked();
    }

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task NoFileAndMoreThanAHundredFiles_Are400(string what)
    {
        (await PostAsync(what, Body([]))).Status.ShouldBe(400);
        (await PostAsync(what, """{"crs":"EPSG:2193"}""")).Status.ShouldBe(400);
        (await PostAsync(what, Body(Enumerable.Range(0, 101).Select(i => (object?)$"ortho/f{i}.tif").ToArray()))).Status
            .ShouldBe(400);
        (await PostAsync(what, Body([null]))).Status.ShouldBe(400);
        NeverAsked();
    }

    [TestCase("not json")]
    [TestCase("[]")]
    public async Task ABodyThatIsNotARequest_Is400(string body)
    {
        (await PostAsync("preview", body)).Status.ShouldBe(400);
        NeverAsked();
    }

    [TestCase(16384, 200)]
    [TestCase(16385, 400)]
    public async Task TheCoordinateSystemText_HasAtMost16384Characters(int length, int expected)
    {
        var (status, body, _) = await PostAsync("preview", Body(["ortho/a.tif"], new string('x', length)));

        status.ShouldBe(expected, body);
        if (expected == 400)
        {
            JsonNode.Parse(body)!["errors"]!["crs"].ShouldNotBeNull();
            NeverAsked();
        }
    }

    [Test]
    public async Task ABlankCoordinateSystemText_Is400()
    {
        (await PostAsync("preview", Body(["ortho/a.tif"], "  "))).Status.ShouldBe(400);
        NeverAsked();
    }

    [Test]
    public async Task ABodyOverTheLimit_Is413_BeforeAnythingIsRead()
    {
        var body = Body(["ortho/a.tif"]) + new string(' ', 1024 * 1024);

        (await PostAsync("preview", body)).Status.ShouldBe(413);
        (await PostAsync("suggestions", body)).Status.ShouldBe(413);
        NeverAsked();
    }

    #endregion

    #region What libddb refuses

    [Test]
    public async Task ATextLibddbRefuses_Is400_AtTheField_WithItsMessage()
    {
        _factory.DdbWrapper.Setup(d => d.PreviewRasterCrs(It.IsAny<string>(), It.IsAny<string[]>(), "abc"))
            .Throws(new DdbInvalidArgumentsException("'abc' is not a coordinate system"));

        var (status, body, _) = await PostAsync("preview", Body(["ortho/a.tif"], "abc"));

        status.ShouldBe(400, body);
        JsonNode.Parse(body)!["errors"]!["crs"]![0]!.GetValue<string>().ShouldBe("'abc' is not a coordinate system");
    }

    [Test]
    public async Task AFailureOfLibddb_IsNotAnInvalidRequest()
    {
        _factory.DdbWrapper.Setup(d => d.SuggestRasterCrs(It.IsAny<string>(), It.IsAny<string[]>()))
            .Throws(new DdbException("database is corrupt"));

        (await PostAsync("suggestions", Body(["ortho/a.tif"]))).Status.ShouldBe(500);
    }

    #endregion

    #region Who can ask

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task TheEditorsOfTheDataset_CanAsk(string what)
    {
        (await PostAsync(what, Body(["ortho/a.tif"]), Owner)).Status.ShouldBe(200);
    }

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task AReaderOfTheDataset_Is403_AndAnAnonymousOne_Is401(string what)
    {
        // The dataset is public: they read it, but a preview starts a process and the task changes files
        (await PostAsync(what, Body(["ortho/a.tif"]), Outsider, PublicDs)).Status.ShouldBe(403);
        (await PostAsync(what, Body(["ortho/a.tif"]), null, PublicDs)).Status.ShouldBe(401);
        NeverAsked();
    }

    [TestCase("preview")]
    [TestCase("suggestions")]
    public async Task APrivateDataset_IsNotAnsweredToTheOthers(string what)
    {
        (await PostAsync(what, Body(["ortho/a.tif"]), Outsider)).Status.ShouldBe(403);
        (await PostAsync(what, Body(["ortho/a.tif"]), null)).Status.ShouldBe(401);
        (await PostAsync(what, Body(["ortho/a.tif"]), Owner, "no-such-ds")).Status.ShouldBe(404);
        NeverAsked();
    }

    [Test]
    public async Task TheAccess_IsCheckedBeforeTheBody()
    {
        (await PostAsync("preview", """{"paths":[]}""", Outsider)).Status.ShouldBe(403);
        (await PostAsync("preview", """{"paths":[]}""", null)).Status.ShouldBe(401);
        (await PostAsync("preview", """{"paths":[]}""", Owner, "no-such-ds")).Status.ShouldBe(404);
    }

    #endregion
}
