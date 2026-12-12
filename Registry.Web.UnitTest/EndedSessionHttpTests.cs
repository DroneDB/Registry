using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using NUnit.Framework;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// What the browser of a user whom an administrator disabled gets while it still sends the auth cookie of that session:
/// the Hub's page (its client routes such as <c>/login</c>) and its static files are served, so the Hub loads and can
/// send the user to the sign-in; every call of the API, the ones that only need a signed-in user (<c>/users/me</c>,
/// the preferences, the storage) among them, is refused with the end of the session; the sign-out clears the cookie and
/// the refresh of the token keeps its 401.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~EndedSessionHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EndedSessionHttpTests : IDisposable
{
    private const string HubPage = "<html>hub</html>";
    private const string HubScript = "console.log('hub');";
    private const string HubScriptPath = "/assets/index-0a1b2c3d.js";
    private const string UserName = "ended-session";
    private const string Password = "Password1234";
    private const string CookieName = "jwtToken";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _token = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();

        // The Hub's build, where the host looks for it (the content root), before the host starts
        var hub = Path.Combine(_factory.RootPath, MagicStrings.SpaRoot);
        Directory.CreateDirectory(Path.Combine(hub, "assets"));
        await File.WriteAllTextAsync(Path.Combine(hub, "index.html"), HubPage);
        await File.WriteAllTextAsync(Path.Combine(hub, HubScriptPath.TrimStart('/')), HubScript);

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
            { AllowAutoRedirect = false, HandleCookies = false });

        await _factory.CreateUserAsync(UserName, password: Password);
        using (var signIn = await _client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
                   new Dictionary<string, string> { ["username"] = UserName, ["password"] = Password })))
        {
            signIn.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await signIn.Content.ReadAsStringAsync());
            _token = body.RootElement.GetProperty("token").GetString()!;
        }

        // The administrator disables the user while its session is open
        using var disable = new HttpRequestMessage(HttpMethod.Post, $"/users/{UserName}/disable").AsUser("admin", isAdmin: true);
        using var disabled = await _client.SendAsync(disable);
        ((int)disabled.StatusCode).ShouldBe(StatusCodes.Status204NoContent);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    // A request of the browser: the auth cookie of the ended session, no Authorization header of its own
    private Task<HttpResponseMessage> SendWithCookieAsync(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", $"{CookieName}={_token}");
        return _client.SendAsync(request);
    }

    [TestCase("/")]
    [TestCase("/login")]
    [TestCase("/r")]
    [TestCase("/r/some-org/some-ds")]
    public async Task TheHubPage_IsServed(string path)
    {
        using var response = await SendWithCookieAsync(HttpMethod.Get, path);

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status200OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(HubPage);
    }

    [Test]
    public async Task TheHubStaticFiles_AreServed()
    {
        using var response = await SendWithCookieAsync(HttpMethod.Get, HubScriptPath);

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status200OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(HubScript);
    }

    [TestCase("/users/me")]
    [TestCase("/users/preferences")]
    [TestCase("/users/storage")]
    [TestCase("/users/meta")]
    [TestCase("/users/notifications/status")]
    [TestCase("/orgs")]
    public async Task EveryCallOfTheApi_EndsTheSession(string path)
    {
        using var response = await SendWithCookieAsync(HttpMethod.Get, path);
        var body = await response.Content.ReadAsStringAsync();

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status403Forbidden, body);
        var problem = JsonNode.Parse(body)!.AsObject();
        problem["sessionEnded"]!.GetValue<bool>().ShouldBeTrue(body);
        problem["detail"]!.GetValue<string>().ShouldBe("The session has ended");
    }

    [Test]
    public async Task TheRefresh_KeepsItsRefusalOfATokenThatCannotBeRenewed()
    {
        using var response = await SendWithCookieAsync(HttpMethod.Post, "/users/authenticate/refresh");
        var body = await response.Content.ReadAsStringAsync();

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status401Unauthorized, body);
        JsonNode.Parse(body)!.AsObject().ContainsKey("sessionEnded").ShouldBeFalse(body);
    }

    [Test]
    public async Task TheSignOut_ClearsTheCookie()
    {
        using var response = await SendWithCookieAsync(HttpMethod.Post, "/users/logout");

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status200OK);
        response.Headers.GetValues("Set-Cookie").ShouldContain(c => c.StartsWith(CookieName + "=;"));
    }

    [Test]
    public async Task TheSignIn_RefusesTheDisabledAccount_AsAnyWrongSignIn()
    {
        using var response = await _client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["username"] = UserName, ["password"] = Password }));
        var body = await response.Content.ReadAsStringAsync();

        ((int)response.StatusCode).ShouldBe(StatusCodes.Status401Unauthorized, body);
        JsonNode.Parse(body)!.AsObject().ContainsKey("sessionEnded").ShouldBeFalse(body);
    }
}
