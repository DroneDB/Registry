using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A request that sends the <c>Authorization</c> header twice (one empty bearer, one valid token, as a script that adds
/// its header to a client's default one) is the client's mistake: a 401, as for a token the server refuses, and no error
/// in the log. It was a 500 with an ERR "Sequence contains more than one matching element" from the
/// revocation check on every endpoint that anyone can read (a public dataset, its OGC services) and on the sign-in.
/// The authentication itself refuses the request, so every endpoint answers alike: an empty header next to a valid one
/// was read as the valid one (the values joined), signed in on /users/me (200) and refused as signed in (403) on the
/// endpoints that anyone may read. The answer is the documented 401: <c>WWW-Authenticate: Bearer</c> and the problem
/// "Not signed in" on the API, the Basic challenge and the exception report of the service on the OGC services, as every
/// other 401 there (also for a token the server refuses: it was the Bearer challenge with the JSON problem).
/// Through HTTP on <see cref="RegistryWebFactory"/>, with the JWT bearer authentication of the host.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~AmbiguousAuthorizationHeaderHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class AmbiguousAuthorizationHeaderHttpTests
{
    private const string User = "twoheaders";
    private const string Password = "Password1234";
    private const string PublicOrg = "two-headers-org";
    private const string PublicDs = "public-ds";
    private const string PublicDatasetUrl = $"/orgs/{PublicOrg}/ds/{PublicDs}";

    private readonly LogCapture _logs = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [SetUp]
    public async Task SetUp()
    {
        _logs.Clear();
        _factory = new RegistryWebFactory(configureServices: services => services.AddSingleton<ILogEventSink>(_logs));
        var owner = await _factory.CreateUserAsync(User, password: Password);
        _client = _factory.CreateClient();

        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns($$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}""");
        _factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
                [new Entry { Path = "file://" + path, Type = EntryType.DroneDB, Properties = TestJson.Props(("entries", 0)) }]);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        Seed.Dataset(context, Seed.Organization(context, PublicOrg, ownerId: owner.Id), PublicDs);
        await context.SaveChangesAsync();
    }

    [TearDown]
    public void TearDown()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> SignInAsync()
    {
        using var response = await _client.PostAsync("/users/authenticate", SignInForm());
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private static FormUrlEncodedContent SignInForm() =>
        new(new Dictionary<string, string> { ["username"] = User, ["password"] = Password });

    // The request with an empty bearer header and then the valid one
    private async Task<HttpResponseMessage> SendWithTwoHeadersAsync(HttpMethod method, string url, string token,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer ");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return await _client.SendAsync(request);
    }

    private void ShouldHaveLoggedNoError() =>
        _logs.AtLeast(LogLevel.Error).ShouldBeEmpty();

    [TestCase(PublicDatasetUrl)]
    [TestCase(PublicDatasetUrl + "/wfs?SERVICE=WFS&REQUEST=GetCapabilities")]
    [TestCase(PublicDatasetUrl + "/wms?SERVICE=WMS&REQUEST=GetCapabilities")]
    public async Task OnWhatAnyoneReads_TwoHeaders_AreA401WithoutAnError(string url)
    {
        var token = await SignInAsync();
        _logs.Clear();

        using var response = await SendWithTwoHeadersAsync(HttpMethod.Get, url, token);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ShouldHaveLoggedNoError();
    }

    [Test]
    public async Task OnWhatNeedsASignIn_TwoHeaders_AreA401AsBefore()
    {
        var token = await SignInAsync();
        _logs.Clear();

        using var response = await SendWithTwoHeadersAsync(HttpMethod.Get, "/users/me", token);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        ShouldHaveLoggedNoError();
    }

    // The sign-in is open to anyone: the headers are not read there, and the credentials of the form sign in
    [Test]
    public async Task OnTheSignIn_TwoHeaders_AreNotRead()
    {
        var token = await SignInAsync();
        _logs.Clear();

        using var response = await SendWithTwoHeadersAsync(HttpMethod.Post, "/users/authenticate", token, SignInForm());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        ShouldHaveLoggedNoError();
    }

    [Test]
    public async Task OneHeader_WithTheValidToken_ReadsThePublicDataset()
    {
        var token = await SignInAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, PublicDatasetUrl);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The marker of the valid token in the cases (the token is known once signed in)
    private const string Valid = "valid";

    private const string OwnOrgDatasetsUrl = $"/orgs/{PublicOrg}/ds";
    private const string WmsCapabilitiesUrl = PublicDatasetUrl + "/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0";
    private const string WfsCapabilitiesUrl = PublicDatasetUrl + "/wfs?SERVICE=WFS&REQUEST=GetCapabilities";
    private const string BuildFileUrl = PublicDatasetUrl + "/build/0123abcd/cog.tif";
    private const string BasicChallenge = "Basic realm=\"DroneDB\"";

    // A GET of url with these Authorization headers, as they arrive at the server (an empty one included: curl
    // -H 'Authorization;'), through the whole pipeline of the host
    private async Task<(HttpResponse Response, string Body)> GetWithHeadersAsync(string url, params string[] values)
    {
        var uri = new Uri("http://localhost" + url);
        var context = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Path = uri.AbsolutePath;
            c.Request.QueryString = new QueryString(uri.Query);
            c.Request.Headers.Authorization = new StringValues(values);
        });
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response, await reader.ReadToEndAsync());
    }

    private static string[] Headers(string token, string first, string second) =>
        [first == Valid ? "Bearer " + token : first, second == Valid ? "Bearer " + token : second];

    private static void ShouldBeTheApis401((HttpResponse Response, string Body) answer)
    {
        answer.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized, answer.Body);
        answer.Response.Headers.WWWAuthenticate.ToString().ShouldStartWith("Bearer");
        answer.Response.ContentType!.ShouldStartWith("application/problem+json");
        using var problem = JsonDocument.Parse(answer.Body);
        problem.RootElement.GetProperty("detail").GetString().ShouldBe("Not signed in");
    }

    private static void ShouldBeTheOgc401((HttpResponse Response, string Body) answer, string report)
    {
        answer.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized, answer.Body);
        answer.Response.Headers.WWWAuthenticate.ToArray().ShouldBe([BasicChallenge]);
        answer.Response.ContentType!.ShouldStartWith("text/xml");
        var root = XDocument.Parse(answer.Body).Root!;
        root.Name.LocalName.ShouldBe(report);
        root.Descendants().Select(e => (string?)e.Attribute("code") ?? (string?)e.Attribute("exceptionCode"))
            .ShouldContain("AuthenticationFailed");
    }

    // An empty header next to the valid one, in either order, a "Bearer " without a token, the valid token twice
    [TestCase("", Valid, "/users/me")]
    [TestCase(Valid, "", "/users/me")]
    [TestCase("Bearer ", Valid, "/users/me")]
    [TestCase(Valid, Valid, "/users/me")]
    [TestCase("", Valid, PublicDatasetUrl)]
    [TestCase(Valid, "", PublicDatasetUrl)]
    [TestCase("", Valid, "/orgs")]
    [TestCase(Valid, "", "/orgs")]
    [TestCase("", Valid, OwnOrgDatasetsUrl)]
    [TestCase(Valid, "", OwnOrgDatasetsUrl)]
    [TestCase(Valid, Valid, OwnOrgDatasetsUrl)]
    public async Task OnTheApi_TwoHeaders_AreTheDocumented401_NeverA403OrTheUser(string first, string second,
        string url)
    {
        var token = await SignInAsync();
        _logs.Clear();

        ShouldBeTheApis401(await GetWithHeadersAsync(url, Headers(token, first, second)));
        ShouldHaveLoggedNoError();
    }

    [TestCase("", Valid, WmsCapabilitiesUrl, "ServiceExceptionReport")]
    [TestCase(Valid, "", WmsCapabilitiesUrl, "ServiceExceptionReport")]
    [TestCase("", Valid, WfsCapabilitiesUrl, "ExceptionReport")]
    [TestCase(Valid, "", WfsCapabilitiesUrl, "ExceptionReport")]
    [TestCase("Bearer ", Valid, WfsCapabilitiesUrl, "ExceptionReport")]
    public async Task OnTheOgcServices_TwoHeaders_AreA401WithTheBasicChallengeAndTheReportOfTheService(string first,
        string second, string url, string report)
    {
        var token = await SignInAsync();
        _logs.Clear();

        ShouldBeTheOgc401(await GetWithHeadersAsync(url, Headers(token, first, second)), report);
        ShouldHaveLoggedNoError();
    }

    // A token the server does not accept is refused there as everywhere, with the challenge of the OGC services
    [TestCase(WmsCapabilitiesUrl, "ServiceExceptionReport")]
    [TestCase(WfsCapabilitiesUrl, "ExceptionReport")]
    public async Task OnTheOgcServices_ARefusedToken_IsA401WithTheBasicChallengeAndTheReportOfTheService(string url,
        string report)
    {
        // As in every test here, what the host logged before (its start-up tasks) is not this request's
        await SignInAsync();
        _logs.Clear();

        ShouldBeTheOgc401(await GetWithHeadersAsync(url, "Bearer not-a-token"), report);
        ShouldHaveLoggedNoError();
    }

    // The build files take Basic credentials too: their 401 has the Basic challenge, with the problem of the API
    [Test]
    public async Task OnABuildFile_TwoHeaders_AreA401WithTheBasicChallenge()
    {
        var token = await SignInAsync();
        _logs.Clear();

        var answer = await GetWithHeadersAsync(BuildFileUrl, Headers(token, "", Valid));

        answer.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized, answer.Body);
        answer.Response.Headers.WWWAuthenticate.ToArray().ShouldBe([BasicChallenge]);
        using var problem = JsonDocument.Parse(answer.Body);
        problem.RootElement.GetProperty("detail").GetString().ShouldBe("Not signed in");
        ShouldHaveLoggedNoError();
    }

    [Test]
    public async Task OneHeader_WithTheValidToken_IsTheUser()
    {
        var token = await SignInAsync();

        var answer = await GetWithHeadersAsync("/users/me", "Bearer " + token);

        answer.Response.StatusCode.ShouldBe(StatusCodes.Status200OK, answer.Body);
        using var me = JsonDocument.Parse(answer.Body);
        me.RootElement.GetProperty("userName").GetString().ShouldBe(User);
    }
}
