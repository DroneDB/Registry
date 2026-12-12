using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Identity;
using Registry.Web.Models.Configuration;
using Registry.Web.Test.Support;
using Registry.Web.Utilities.Auth;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A password change ends the other sessions of the user: the JWT carries the security stamp the user had when it was
/// issued, and a token with an old stamp is refused on every request and on a refresh, at once (the snapshot cache is
/// invalidated), while the token that the change itself returns carries the new stamp. A token without the claim,
/// issued before it existed, is accepted until it expires. On an endpoint that serves anonymous callers as well (a
/// public dataset) a refused token in the Authorization header is a 401 too, so the Hub signs out; the same token in the
/// auth cookie, which the browser sends with every request, leaves the request anonymous.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SecurityStampHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SecurityStampHttpTests
{
    private const string Password = "Password1234";
    private const string NewPassword = "Another5678pw";
    private const string PublicOrg = "sessions-org";
    private const string PublicDs = "public-ds";
    private const string PublicDatasetUrl = $"/orgs/{PublicOrg}/ds/{PublicDs}";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new RegistryWebFactory();
        var owner = await _factory.CreateUserAsync("sessions", password: Password);
        _client = _factory.CreateClient();
        await SeedPublicDatasetAsync(owner.Id);
    }

    // A dataset that anyone reads, of an organization of the user: what the Hub shows to visitors and users alike
    private async Task SeedPublicDatasetAsync(string ownerId)
    {
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns($$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}""");
        _factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
                [new Entry { Path = "file://" + path, Type = EntryType.DroneDB, Properties = TestJson.Props(("entries", 0)) }]);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        Seed.Dataset(context, Seed.Organization(context, PublicOrg, ownerId: ownerId), PublicDs);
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
        using var response = await _client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["username"] = "sessions", ["password"] = Password }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await TokenOfAsync(response);
    }

    private static async Task<string> TokenOfAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string url, string token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private Task<HttpStatusCode> MeAsync(string token) => SendAsync(HttpMethod.Get, "/users/me", token);

    // The public dataset read with the token in the Authorization header, or with none
    private async Task<HttpStatusCode> PublicDatasetAsync(string? token)
    {
        if (token != null)
            return await SendAsync(HttpMethod.Get, PublicDatasetUrl, token);
        using var response = await _client.GetAsync(PublicDatasetUrl);
        return response.StatusCode;
    }

    private Task<HttpStatusCode> RefreshAsync(string token) =>
        SendAsync(HttpMethod.Post, "/users/authenticate/refresh", token);

    private async Task<string> ChangePasswordAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/users/changepwd")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["oldPassword"] = Password, ["newPassword"] = NewPassword
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await TokenOfAsync(response);
    }

    [Test]
    public async Task AfterAPasswordChange_TheOtherTokens_AreRefusedAtOnce_AndTheReturnedOneWorks()
    {
        var other = await SignInAsync();
        var changing = await SignInAsync();
        // The other session was seen just before the change: its stamp is in the snapshot cache
        (await MeAsync(other)).ShouldBe(HttpStatusCode.OK);

        var returned = await ChangePasswordAsync(changing);

        (await MeAsync(other)).ShouldBe(HttpStatusCode.Unauthorized);
        (await RefreshAsync(other)).ShouldBe(HttpStatusCode.Unauthorized);
        (await MeAsync(changing)).ShouldBe(HttpStatusCode.Unauthorized);

        // The Hub stores the token the change returns: the user who changed the password stays signed in
        (await MeAsync(returned)).ShouldBe(HttpStatusCode.OK);
        (await RefreshAsync(returned)).ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task AfterAPasswordChange_AnOldToken_IsRefusedOnAPublicDataset_WhileNoTokenAndTheNewOneAreServed()
    {
        var other = await SignInAsync();
        (await PublicDatasetAsync(other)).ShouldBe(HttpStatusCode.OK);

        var returned = await ChangePasswordAsync(await SignInAsync());

        // Served as anonymous, the tab of the other session would still look signed in
        (await PublicDatasetAsync(other)).ShouldBe(HttpStatusCode.Unauthorized);
        (await PublicDatasetAsync(null)).ShouldBe(HttpStatusCode.OK);
        (await PublicDatasetAsync(returned)).ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task TheRefusalOfAnOldToken_IsTheNotSignedInProblem_WithTheBearerChallenge()
    {
        var other = await SignInAsync();
        await ChangePasswordAsync(await SignInAsync());

        using var request = new HttpRequestMessage(HttpMethod.Get, PublicDatasetUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", other);
        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldContain(h => h.Scheme == "Bearer");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("detail").GetString().ShouldBe(AccessDeniedMessages.NotSignedIn);
    }

    [Test]
    public async Task AnExpiredOrForgedToken_IsRefusedOnAPublicDataset_AsAnOldOne()
    {
        var user = await UserIdAsync();

        (await PublicDatasetAsync(Issue(user, expired: true))).ShouldBe(HttpStatusCode.Unauthorized);
        (await PublicDatasetAsync(Issue(user, secret: new string('x', 64)))).ShouldBe(HttpStatusCode.Unauthorized);
        (await PublicDatasetAsync("not-a-token")).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task AnOldTokenInTheAuthCookie_LeavesThePublicDatasetReadable_AndTheSignInWorks()
    {
        var other = await SignInAsync();
        await ChangePasswordAsync(await SignInAsync());
        var cookie = $"{_factory.Services.GetRequiredService<IOptions<AuthTokenOptions>>().Value.AuthCookieName}={other}";

        // The browser sends the cookie with every request of the page, which may have no session to end
        using var read = new HttpRequestMessage(HttpMethod.Get, PublicDatasetUrl);
        read.Headers.Add("Cookie", cookie);
        using var readResponse = await _client.SendAsync(read);
        readResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        // The sign-in and the sign-out allow anonymous callers: a token they do not use never stops them
        using var signIn = new HttpRequestMessage(HttpMethod.Post, "/users/authenticate")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "sessions", ["password"] = NewPassword
            })
        };
        signIn.Headers.Authorization = new AuthenticationHeaderValue("Bearer", other);
        using var signInResponse = await _client.SendAsync(signIn);
        signInResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, "/users/logout", other)).ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task ARefresh_IssuesATokenWithTheCurrentStamp()
    {
        var token = await SignInAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/users/authenticate/refresh");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var refreshed = await TokenOfAsync(response);

        new JwtSecurityTokenHandler().ReadJwtToken(refreshed).Claims
            .ShouldContain(c => c.Type == Policies.SecurityStampClaimType && c.Value.Length > 0);
        (await MeAsync(refreshed)).ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task ATokenWithoutAStamp_IsAcceptedUntilItExpires()
    {
        var user = await UserIdAsync();
        var unstamped = IssueWithoutStamp(user);

        (await MeAsync(unstamped)).ShouldBe(HttpStatusCode.OK);

        // A password change does not end it (it has no stamp to compare), the refresh gives the stamped token
        await ChangePasswordAsync(await SignInAsync());
        (await MeAsync(unstamped)).ShouldBe(HttpStatusCode.OK);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/users/authenticate/refresh");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", unstamped);
        using var response = await _client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        new JwtSecurityTokenHandler().ReadJwtToken(await TokenOfAsync(response)).Claims
            .ShouldContain(c => c.Type == Policies.SecurityStampClaimType);
    }

    [Test]
    public async Task AnAdminReset_EndsTheSessionsOfTheUser()
    {
        var session = await SignInAsync();
        (await MeAsync(session)).ShouldBe(HttpStatusCode.OK);

        using var request = new HttpRequestMessage(HttpMethod.Put, "/users/sessions/changepwd")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { newPassword = NewPassword }),
                Encoding.UTF8, "application/json")
        }.AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var reset = await _client.SendAsync(request);
        reset.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await MeAsync(session)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    private async Task<string> UserIdAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Registry.Web.Identity.Models.User>>();
        return (await users.FindByNameAsync("sessions"))!.Id;
    }

    // A token as the issuer made them before the stamp: the user id and the admin flag only
    private string IssueWithoutStamp(string userId) => Issue(userId);

    // A token without a stamp, signed with the instance's secret unless another is given; an expired one ended a day ago
    private string Issue(string userId, bool expired = false, string? secret = null)
    {
        secret ??= _factory.Services.GetRequiredService<IOptions<AuthTokenOptions>>().Value.Secret!;
        var now = DateTime.UtcNow;
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(ClaimTypes.Name, userId),
                new Claim(ApplicationDbContext.AdminRoleName.ToLowerInvariant(), "False", ClaimValueTypes.Boolean)
            ]),
            NotBefore = expired ? now.AddDays(-2) : null,
            IssuedAt = expired ? now.AddDays(-2) : null,
            Expires = expired ? now.AddDays(-1) : now.AddDays(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(secret)),
                SecurityAlgorithms.HmacSha256Signature)
        }));
    }
}
