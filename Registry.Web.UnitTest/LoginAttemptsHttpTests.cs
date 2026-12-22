using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Test.Support;
using System.Net.Http.Headers;
using System.Text;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// POST /users/authenticate: a wrong password counts toward Identity's lockout (5 failures lock the account for 5
/// minutes, and a locked account is refused with 429 and Retry-After even with its right password), and each client
/// address has a few attempts per minute (SignInThrottle), whatever accounts it tries. The same attempts are counted for
/// HTTP Basic credentials (OGC clients), but only the wrong ones: a client with the right password sends them with every
/// request and is never limited. With an external login service, also what the Registry answers when the service
/// refuses, reports no active plan or cannot answer. Each test has its own application, so it starts with a fresh window
/// of attempts.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~LoginAttemptsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class LoginAttemptsHttpTests
{
    private const string Password = "Password1234";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [SetUp]
    public void SetUp()
    {
        _factory = new RegistryWebFactory();
        _client = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> SignInAsync(string userName, string password) =>
        await _client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["username"] = userName, ["password"] = password }));

    private async Task<int> FailuresOfAsync(string userName)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        return await users.GetAccessFailedCountAsync((await users.FindByNameAsync(userName))!);
    }

    [Test]
    public async Task FiveWrongPasswords_LockTheAccount_AndItsRightPasswordIsRefused()
    {
        await _factory.CreateUserAsync("guessed", password: Password);

        for (var i = 1; i < 5; i++)
        {
            using var wrong = await SignInAsync("guessed", "not-the-password");
            wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        (await FailuresOfAsync("guessed")).ShouldBe(4);

        // The fifth failure reaches Identity's limit (MaxFailedAccessAttempts)
        using (var fifth = await SignInAsync("guessed", "not-the-password"))
            fifth.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        using var right = await SignInAsync("guessed", Password);
        right.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        right.Headers.RetryAfter.ShouldNotBeNull();
        right.Headers.RetryAfter.Delta.ShouldNotBeNull().ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Test]
    public async Task ARightPassword_SignsIn_AndClearsTheFailures()
    {
        await _factory.CreateUserAsync("forgetful", password: Password);

        for (var i = 0; i < 3; i++)
        {
            using var wrong = await SignInAsync("forgetful", "not-the-password");
            wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        (await FailuresOfAsync("forgetful")).ShouldBe(3);

        using var right = await SignInAsync("forgetful", Password);
        right.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await FailuresOfAsync("forgetful")).ShouldBe(0);
    }

    [Test]
    public async Task OneClientAddress_HasAFewAttemptsPerMinute_WhateverAccountsItTries()
    {
        // Accounts that do not exist: no lockout can answer, only the limit of the address
        for (var i = 0; i < SignInThrottle.PermitsPerMinute; i++)
        {
            using var attempt = await SignInAsync($"nobody{i}", "a-password");
            attempt.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var over = await SignInAsync("nobody-else", "a-password");
        over.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        over.Headers.RetryAfter.ShouldNotBeNull();
    }
    [Test]
    public async Task TheSignInLimit_AnswersProblemDetails_WithRetryAfter()
    {
        for (var i = 0; i < SignInThrottle.PermitsPerMinute; i++)
        {
            using var attempt = await SignInAsync($"nobody{i}", "a-password");
            attempt.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var over = await SignInAsync("nobody", "a-password");
        over.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        over.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        over.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldNotBeNull().ShouldBeGreaterThan(TimeSpan.Zero);
        using var body = JsonDocument.Parse(await over.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetInt32().ShouldBe(429);
        body.RootElement.GetProperty("detail").GetString().ShouldBe("Too many sign-in attempts, try again in 1 minute");
        over.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task WrongBasicCredentials_AreLimitedLikeTheSignIn_AndTheLimitedOnesNeverReachTheLoginManager()
    {
        var logins = new CountingLoginManager();
        using var factory = CountingFactory(logins);
        using var client = factory.CreateClient();

        // Another name each time: five wrong passwords of one name would lock it before the address is spent
        for (var i = 0; i < SignInThrottle.PermitsPerMinute; i++)
        {
            using var wrong = await client.SendAsync(WmsRequest($"qgis{i}", "not-the-password"));
            wrong.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }
        logins.Calls.ShouldBe(SignInThrottle.PermitsPerMinute);

        using var over = await client.SendAsync(WmsRequest("qgis", "not-the-password"));
        over.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        over.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        over.Headers.RetryAfter.ShouldNotBeNull();
        logins.Calls.ShouldBe(SignInThrottle.PermitsPerMinute);

        // The address is spent for every way of presenting a password, the sign-in included
        using var signIn = await client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["username"] = "qgis", ["password"] = Password }));
        signIn.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Test]
    public async Task RightBasicCredentials_AreNeverLimited()
    {
        var logins = new CountingLoginManager();
        using var factory = CountingFactory(logins);
        await factory.CreateUserAsync("qgis", password: Password);
        using var client = factory.CreateClient();

        // A map client sends its credentials with every tile: far more than the sign-in allows
        for (var i = 0; i < 5 * SignInThrottle.PermitsPerMinute; i++)
        {
            using var response = await client.SendAsync(WmsRequest("qgis", Password));
            response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }
        logins.Calls.ShouldBe(5 * SignInThrottle.PermitsPerMinute);

        // ... and they did not use up the attempts of wrong ones
        using var wrong = await client.SendAsync(WmsRequest("qgis", "not-the-password"));
        wrong.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    private const string NoPlan =
        "Your account has no active plan or trial. Renew it on the website where you registered, then sign in again.";

    private const string Unavailable = "Sign-in is not available at the moment. Try again in a few minutes.";

    // The service says nothing about the credentials when it cannot answer, so that is no refusal; and an account
    // without a plan has the right password, which it must be told
    [TestCase(402, "{}", null, 402, NoPlan)]
    [TestCase(500, "", null, 503, Unavailable)]
    [TestCase(200, "", typeof(HttpRequestException), 503, Unavailable)]
    [TestCase(200, "", typeof(TaskCanceledException), 503, Unavailable)]
    [TestCase(200, "<html>maintenance</html>", null, 503, Unavailable)]
    [TestCase(403, "{}", null, 401, "Unauthorized")]
    [TestCase(401, "{}", null, 401, "Unauthorized")]
    public async Task WhatTheExternalServiceAnswers_IsWhatTheSignInSays(int serviceStatus, string body, Type? failure,
        int status, string detail)
    {
        using var factory = ExternalFactory(new ExternalSignInEmailTests.LoginService(body,
            (HttpStatusCode)serviceStatus, failure == null ? null : (Exception)Activator.CreateInstance(failure)!));
        using var client = factory.CreateClient();

        Dictionary<string, string>[] signIns =
        [
            new() { ["username"] = "jane", ["password"] = Password },
            new() { ["token"] = "a-token" }
        ];
        foreach (var form in signIns)
        {
            using var response = await client.PostAsync("/users/authenticate", new FormUrlEncodedContent(form));

            var text = await response.Content.ReadAsStringAsync();
            ((int)response.StatusCode).ShouldBe(status, text);
            var problem = JsonNode.Parse(text)!;
            problem["detail"]!.GetValue<string>().ShouldBe(detail);
            if (status == 402)
                problem["noRetry"]!.GetValue<bool>().ShouldBeTrue();
            (response.Headers.RetryAfter != null).ShouldBe(status == 503);
        }
    }

    [TestCase(402, false)]
    [TestCase(503, false)]
    [TestCase(401, true)]
    public async Task BasicCredentialsNotAccepted_ReadPublicDataAsAnonymous_AndOnlyWrongOnesUseUpAttempts(
        int serviceStatus, bool usesAttempts)
    {
        using var factory = ExternalFactory(
            new ExternalSignInEmailTests.LoginService("{}", (HttpStatusCode)serviceStatus));
        factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns($$"""{"data":{{(int)Visibility.Public}},"id":"v","mtime":0}""");
        using var client = factory.CreateClient();
        // The public dataset of an organization is read anonymously while its owner is active
        var owner = await factory.CreateUserAsync("owner");
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            Seed.Dataset(context, Seed.Organization(context, "open-org", isPublic: true, ownerId: owner.Id),
                "open-ds");
            await context.SaveChangesAsync();
        }

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < SignInThrottle.PermitsPerMinute + 3; i++)
        {
            // Another name each time: only the limit of the address can answer
            var request = WmsRequest($"qgis{i}", Password);
            request.RequestUri = new Uri("/orgs/open-org/ds/open-ds/ogcapi/conformance", UriKind.Relative);
            using var response = await client.SendAsync(request);
            statuses.Add(response.StatusCode);
        }

        statuses.Take(SignInThrottle.PermitsPerMinute).ShouldAllBe(s => s == HttpStatusCode.OK);
        statuses.Skip(SignInThrottle.PermitsPerMinute).ShouldAllBe(s =>
            s == (usesAttempts ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK));
    }

    private static RegistryWebFactory ExternalFactory(ExternalSignInEmailTests.LoginService service) =>
        new(new Dictionary<string, string> { ["AppSettings:ExternalAuthUrl"] = "https://login.example/auth" },
            services => services.AddHttpClient(Microsoft.Extensions.Options.Options.DefaultName)
                .ConfigurePrimaryHttpMessageHandler(() => service));

    /// <summary>
    /// The answers to <see cref="LockoutAttempts"/> sign-ins of <paramref name="userName"/> in an application of their
    /// own (a fresh window of attempts for the address): the first five with a wrong password, the last with
    /// <see cref="Password"/>. With <paramref name="accountExists"/> the account is made first.
    /// </summary>
    private static async Task<List<Answer>> LockoutAnswersAsync(string userName, bool accountExists,
        Func<HttpClient, string, string, Task<HttpResponseMessage>> send)
    {
        using var factory = new RegistryWebFactory();
        if (accountExists)
            await factory.CreateUserAsync(userName, password: Password);
        using var client = factory.CreateClient();

        var answers = new List<Answer>();
        for (var i = 1; i <= LockoutAttempts; i++)
        {
            using var response = await send(client, userName, i < LockoutAttempts ? "not-the-password" : Password);
            answers.Add(await Answer.OfAsync(response));
        }
        return answers;
    }

    /// <summary>Five wrong passwords and then the right one.</summary>
    private const int LockoutAttempts = 6;

    private static Task<HttpResponseMessage> SignInWith(HttpClient client, string userName, string password) =>
        client.PostAsync("/users/authenticate", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["username"] = userName, ["password"] = password }));

    private static Task<HttpResponseMessage> BasicWith(HttpClient client, string userName, string password) =>
        client.SendAsync(WmsRequest(userName, password));

    [Test]
    public async Task ANameThatIsNoAccount_IsLockedOut_ExactlyAsAnAccountIs()
    {
        var account = await LockoutAnswersAsync("someone", accountExists: true, SignInWith);
        var nobody = await LockoutAnswersAsync("someone", accountExists: false, SignInWith);

        account.Select(a => a.Status).ShouldBe([
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,
            HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests
        ]);
        // Status, Retry-After and body (but its trace id) are the same, attempt by attempt: the answer does not tell
        // whether the account exists
        nobody.ShouldBe(account);
        account[4].RetryAfterSeconds.ShouldBe(300);
        account[4].Detail.ShouldBe("Too many sign-in attempts, try again in 5 minutes");
    }

    [Test]
    public async Task ANameThatIsNoAccount_IsLockedOut_ExactlyAsAnAccountIs_WithHttpBasic()
    {
        var account = await LockoutAnswersAsync("someone", accountExists: true, BasicWith);
        var nobody = await LockoutAnswersAsync("someone", accountExists: false, BasicWith);

        account.Take(4).ShouldAllBe(a => a.Status != HttpStatusCode.TooManyRequests);
        account.Skip(4).ShouldAllBe(a => a.Status == HttpStatusCode.TooManyRequests);
        nobody.ShouldBe(account);
        account[5].Detail.ShouldBe("Too many sign-in attempts, try again in 5 minutes");
    }

    [Test]
    public async Task ANameThatIsNoAccount_IsOneName_WhateverItsCase_AsAnAccountIs()
    {
        for (var i = 1; i < 5; i++)
        {
            using var wrong = await SignInAsync(i % 2 == 0 ? "Ghost" : "GHOST", "a-password");
            wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var fifth = await SignInAsync("ghost", "a-password");
        fifth.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Test]
    public async Task TheLockoutAndTheLimitOfTheAddress_SayTheSame_ButForTheWait()
    {
        var lockout = (await LockoutAnswersAsync("someone", accountExists: true, SignInWith))[4];

        for (var i = 0; i < SignInThrottle.PermitsPerMinute; i++)
        {
            using var attempt = await SignInAsync($"nobody{i}", "a-password");
            attempt.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        using var over = await SignInAsync("nobody-else", "a-password");
        var limit = await Answer.OfAsync(over);

        lockout.Status.ShouldBe(HttpStatusCode.TooManyRequests);
        lockout.RetryAfterSeconds.ShouldBe(300);
        lockout.Detail.ShouldBe("Too many sign-in attempts, try again in 5 minutes");
        limit.Status.ShouldBe(HttpStatusCode.TooManyRequests);
        limit.RetryAfterSeconds.ShouldBe(60);
        limit.Detail.ShouldBe("Too many sign-in attempts, try again in 1 minute");
    }

    /// <summary>
    /// What a client can tell of an answer: status, Retry-After, the message and the rest of the ProblemDetails body
    /// (without its trace id, which is another for every request).
    /// </summary>
    private sealed record Answer(HttpStatusCode Status, int? RetryAfterSeconds, string? Detail, string Body)
    {
        public static async Task<Answer> OfAsync(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            string? detail = null;
            var body = text;
            if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
            {
                var json = JsonNode.Parse(text)!.AsObject();
                json.Remove("traceId");
                detail = json["detail"]?.GetValue<string>();
                json.Remove("detail");
                body = json.ToJsonString();
            }
            var retryAfter = response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalSeconds : (int?)null;
            return new Answer(response.StatusCode, retryAfter, detail, body);
        }
    }

    private static RegistryWebFactory CountingFactory(CountingLoginManager logins) =>
        new(configureServices: services =>
        {
            services.RemoveAll<ILoginManager>();
            services.AddScoped<ILoginManager>(sp =>
                logins.Around(ActivatorUtilities.CreateInstance<LocalLoginManager>(sp)));
        });

    private static HttpRequestMessage WmsRequest(string userName, string password) =>
        new(HttpMethod.Get, "/orgs/qgis-org/ds/qgis-ds/wms?service=WMS&request=GetCapabilities")
        {
            Headers =
            {
                Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}")))
            }
        };

    /// <summary>Counts the passwords the login provider is asked to check; the checks are the real ones.</summary>
    private sealed class CountingLoginManager
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ILoginManager Around(ILoginManager inner) => new Counted(this, inner);

        private sealed class Counted(CountingLoginManager owner, ILoginManager inner) : ILoginManager
        {
            public Task<LoginResultDto> CheckAccess(string userName, string password)
            {
                Interlocked.Increment(ref owner._calls);
                return inner.CheckAccess(userName, password);
            }

            public Task<LoginResultDto> CheckAccess(string token) => inner.CheckAccess(token);

            public AuthProviderCapabilities Capabilities => inner.Capabilities;
        }
    }
}
