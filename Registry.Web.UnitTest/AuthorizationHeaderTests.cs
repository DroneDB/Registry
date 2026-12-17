using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers;
using Registry.Web.Utilities.Auth;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Every reader of the <c>Authorization</c> header reads it through <see cref="AuthorizationHeader"/>: one value is
/// read, its scheme in any case; a header sent twice is ambiguous and none of its values is read (the revocation check
/// threw "Sequence contains more than one matching element" on it, a 500).
/// </summary>
[TestFixture]
public class AuthorizationHeaderTests
{
    private static HttpRequest Request(params string[] values)
    {
        var http = new DefaultHttpContext();
        if (values.Length > 0)
            http.Request.Headers.Authorization = new StringValues(values);
        return http.Request;
    }

    [Test]
    public void NoHeader_IsNotPresent()
    {
        var header = AuthorizationHeader.Of(Request());

        header.IsPresent.ShouldBeFalse();
        header.IsAmbiguous.ShouldBeFalse();
        header.BearerToken.ShouldBeNull();
    }

    [TestCase("Bearer abc", "abc")]
    [TestCase("bearer  abc ", "abc")]
    [TestCase("Bearer", "")]
    [TestCase("Bearer ", "")]
    [TestCase("Basic abc", null)]
    [TestCase("Bearerabc", null)]
    public void OneHeader_GivesItsBearerToken(string value, string? token)
    {
        var header = AuthorizationHeader.Of(Request(value));

        header.IsPresent.ShouldBeTrue();
        header.IsAmbiguous.ShouldBeFalse();
        header.BearerToken.ShouldBe(token);
    }

    [TestCase("Basic dXNlcjo=", "dXNlcjo=")]
    [TestCase("BASIC dXNlcjo=", "dXNlcjo=")]
    [TestCase("Bearer dXNlcjo=", null)]
    public void OneHeader_GivesItsBasicCredentials(string value, string? credentials) =>
        AuthorizationHeader.Of(Request(value)).BasicCredentials.ShouldBe(credentials);

    [TestCase("Bearer ", "Bearer abc")]
    [TestCase("Bearer abc", "Bearer abc")]
    [TestCase("Basic dXNlcjo=", "Bearer abc")]
    public void TwoHeaders_AreAmbiguous_AndNoneIsRead(string first, string second)
    {
        var header = AuthorizationHeader.Of(Request(first, second));

        header.IsPresent.ShouldBeTrue();
        header.IsAmbiguous.ShouldBeTrue();
        header.Value.ShouldBeNull();
        header.BearerToken.ShouldBeNull();
        header.BasicCredentials.ShouldBeNull();
    }

    private static TokenManager Tokens(HttpRequest request, params string[] revoked) => new(
        new HttpContextAccessor { HttpContext = request.HttpContext },
        Microsoft.Extensions.Options.Options.Create(new AuthTokenOptions { AuthCookieName = "jwt", RevokedTokens = revoked }));

    [Test]
    public void TheRevocationCheck_OfTwoHeaders_DoesNotThrow()
    {
        Tokens(Request("Bearer ", "Bearer abc")).IsCurrentActiveToken().ShouldBeTrue();
    }

    [Test]
    public void TheRevocationCheck_StillRefusesARevokedToken()
    {
        Tokens(Request("Bearer abc"), "abc").IsCurrentActiveToken().ShouldBeFalse();
        Tokens(Request("bearer abc"), "abc").IsCurrentActiveToken().ShouldBeFalse();
        Tokens(Request("Bearer other"), "abc").IsCurrentActiveToken().ShouldBeTrue();
    }

    [Test]
    public void TheRevocationCheck_ReadsTheCookie_WhenThereIsNoHeader()
    {
        var request = Request();
        request.Headers.Cookie = "jwt=abc";

        Tokens(request, "abc").IsCurrentActiveToken().ShouldBeFalse();
    }
}
