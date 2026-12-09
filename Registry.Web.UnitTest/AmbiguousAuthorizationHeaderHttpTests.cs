using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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
/// Through HTTP on <see cref="RegistryWebFactory"/>.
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
}
