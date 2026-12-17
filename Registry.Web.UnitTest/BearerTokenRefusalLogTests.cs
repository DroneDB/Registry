using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Test.Support;
using Registry.Web.Utilities.Auth;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A bearer token the server refuses is a 401 and one line of the log with its reason, at Information, without the
/// record of the JWT bearer handler that carried the stack of IdentityModel: a malformed token, and the refusals of a
/// real token (another key, expired), which stay in the log. Through HTTP on <see cref="RegistryWebFactory"/>, whose
/// host logs through the same Serilog setup as the server.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~BearerTokenRefusalLogTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class BearerTokenRefusalLogTests : IDisposable
{
    private readonly LogCapture _logs = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(
            new Dictionary<string, string> { ["Serilog:LevelSwitches:$controlSwitch"] = "Information" },
            services => services.AddSingleton<ILogEventSink>(_logs));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<HttpStatusCode> SendWithTokenAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/users/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private string Token(bool expired = false, string? secret = null)
    {
        secret ??= _factory.Services.GetRequiredService<IOptions<AuthTokenOptions>>().Value.Secret!;
        var now = DateTime.UtcNow;
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim(ClaimTypes.Name, "nobody")]),
            NotBefore = expired ? now.AddDays(-2) : null,
            IssuedAt = expired ? now.AddDays(-2) : null,
            Expires = expired ? now.AddDays(-1) : now.AddDays(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(secret)),
                SecurityAlgorithms.HmacSha256Signature)
        }));
    }

    // The records of the JWT bearer handler for the request: its line of the refusal (and of the challenge that answers
    // it with the 401), and not its record with the stack. The capture renders the values of a template quoted
    private LogRecord TheOneLineOfTheRefusal(string reasonCode)
    {
        var records = _logs.Records.Where(r => r.Category == BearerTokenRefusalLog.HandlerCategory)
            .Select(r => r with { Message = r.Message.Replace("\"", "", StringComparison.Ordinal) }).ToArray();
        records.ShouldNotContain(r => r.Message.StartsWith("Failed to validate the token", StringComparison.Ordinal));
        // The host's start-up tasks may log about the factory's fakes: only the records of the authentication count
        _logs.Records.Where(r => r.Exception != null &&
                                 r.Category.StartsWith("Microsoft.AspNetCore.Authentication", StringComparison.Ordinal))
            .ShouldBeEmpty();

        var refusal = records.Where(r => r.Message.StartsWith("Bearer was not authenticated. Failure message: ",
            StringComparison.Ordinal)).ShouldHaveSingleItem();
        refusal.Level.ShouldBe(LogLevel.Information);
        refusal.Exception.ShouldBeNull();
        refusal.Message.ShouldContain(reasonCode);
        return refusal;
    }

    [Test]
    public async Task AMalformedToken_Is401_AndOneLineWithItsReasonWithoutAStack()
    {
        _logs.Clear();

        (await SendWithTokenAsync("not-a-jwt")).ShouldBe(HttpStatusCode.Unauthorized);

        var refusal = TheOneLineOfTheRefusal("IDX14100");
        // The token is the client's input: IdentityModel leaves it out of its message
        refusal.Message.ShouldNotContain("not-a-jwt");
    }

    [Test]
    public async Task ATokenSignedWithAnotherKey_Is401_AndStaysInTheLogAsOneLine()
    {
        _logs.Clear();

        (await SendWithTokenAsync(Token(secret: new string('k', 64)))).ShouldBe(HttpStatusCode.Unauthorized);

        TheOneLineOfTheRefusal("IDX10517");
    }

    [Test]
    public async Task AnExpiredToken_Is401_AndStaysInTheLogAsOneLine()
    {
        _logs.Clear();

        (await SendWithTokenAsync(Token(expired: true))).ShouldBe(HttpStatusCode.Unauthorized);

        TheOneLineOfTheRefusal("IDX10223");
    }

    // The filter leaves out the handler's record of a refused token only: its other records, and the same event name
    // of another category, are kept
    [TestCase("Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler", "TokenValidationFailed", false)]
    [TestCase("Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler", "ErrorProcessingMessage", true)]
    [TestCase("Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler", null, true)]
    [TestCase("Registry.Web.Something", "TokenValidationFailed", true)]
    public void TheFilter_LeavesOutTheHandlersRecordOfARefusedTokenOnly(string category, string? eventName, bool kept)
    {
        var properties = new List<LogEventProperty>
        {
            new(Constants.SourceContextPropertyName, new ScalarValue(category))
        };
        if (eventName != null)
            properties.Add(new LogEventProperty("EventId", new StructureValue(
            [
                new LogEventProperty("Id", new ScalarValue(1)), new LogEventProperty("Name", new ScalarValue(eventName))
            ])));
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, new InvalidOperationException(),
            new MessageTemplateParser().Parse("Failed to validate the token."), properties);

        new BearerTokenRefusalLog().IsEnabled(logEvent).ShouldBe(kept);
    }
}
