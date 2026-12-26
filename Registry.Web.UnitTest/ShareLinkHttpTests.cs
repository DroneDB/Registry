using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.ShareLinks;
using Registry.Web.Test.Baselines;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Share links through HTTP: their management, the order of the checks that open one, the cookie of the link session
/// and what a visitor with it reads.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ShareLinkHttpTests : DatasetAccessFixture
{
    private const string Ds = "/orgs/" + PrivateOrg + "/ds/" + PrivateDs;
    private const string OtherDs = "/orgs/" + PrivateOrg + "/ds/sharelinks-other";
    private const string UnlistedDs = "/orgs/" + PrivateOrg + "/ds/sharelinks-unlisted";
    private const string Links = Ds + "/links";
    private const string Open = "/share/links/open";
    private const string DestinationOrg = "sharelinks-destination";
    private const string OwnerlessDs = "/orgs/sharelinks-ownerless/ds/survey";

    // Keeps no cookie: each request says which session it has
    private HttpClient _visitor = null!;

    private readonly LogCapture _logs = new();

    // The clock of the share links only: the end dates, the sessions and the hour of the guesses
    private readonly FakeTime _time = new(DateTime.UtcNow);

    // The clock of the management: a change reads it after it checked the version and before it saves
    private readonly HookedTime _managerTime;

    public ShareLinkHttpTests() => _managerTime = new HookedTime(_time);

    private sealed class HookedTime(TimeProvider inner) : TimeProvider
    {
        /// <summary>Runs once, at the next reading of the clock.</summary>
        public Action? OnNextRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var hook = OnNextRead;
            OnNextRead = null;
            hook?.Invoke();
            return inner.GetUtcNow();
        }
    }

    // The request lines of the framework and of the request log too
    protected override IDictionary<string, string> FactorySettings => new Dictionary<string, string>
    {
        ["Serilog:LevelSwitches:$controlSwitch"] = "Debug"
    };

    protected override Action<IServiceCollection> FactoryServices => services =>
    {
        services.AddSingleton<ILogEventSink>(_logs);
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ShareLinkGuessLimits>(sp, _time));
        services.AddScoped<IShareLinkSessions>(sp => ActivatorUtilities.CreateInstance<ShareLinkSessions>(sp, _time));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<ShareLinkManager>(sp, _managerTime));
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<ShareLinkOpener>(sp, _time));
    };

    [OneTimeSetUp]
    public void CreateVisitor() =>
        _visitor = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

    [OneTimeTearDown]
    public void DisposeVisitor() => _visitor.Dispose();

    protected override async Task SeedAsync(RegistryContext context)
    {
        var org = await context.Organizations.SingleAsync(o => o.Slug == PrivateOrg);
        Seed.Dataset(context, org, "sharelinks-other");
        foreach (var slug in new[] { "sharelinks-sessions", "sharelinks-limits", "sharelinks-moving", "sharelinks-deleted", "sharelinks-editors" })
            Seed.Dataset(context, org, slug);
        Seed.Organization(context, DestinationOrg, ownerId: UserIds[OwnerUser]);
        Seed.Dataset(context, Seed.Organization(context, "sharelinks-ownerless"), "survey");
        var unlisted = Seed.Dataset(context, org, "sharelinks-unlisted").InternalRef;
        await context.SaveChangesAsync();

        Factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), Services.Adapters.SafeMetaManager.VisibilityField,
                It.IsAny<string?>()))
            .Returns((string ddbPath, string _, string? _) => ddbPath.Contains(unlisted.ToString(), StringComparison.Ordinal)
                ? $$"""{"data":{{(int)Visibility.Unlisted}},"id":"v","mtime":0}"""
                : throw new DdbException("Key not found"));
        Factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);
        // The root entry, with a stored property that says what only the server says
        Factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
            [
                new Entry
                {
                    Path = "file://" + path.Replace('\\', '/'),
                    Type = EntryType.DroneDB,
                    Properties = new Dictionary<string, JsonElement>
                    {
                        ["sharedLink"] = JsonSerializer.SerializeToElement("stored")
                    }
                }
            ]);
    }

    private async Task<JsonObject> CreateLinkAsync(string body, string url = Links)
    {
        var (response, text, json) = await SendAsync(Request(HttpMethod.Post, url, Caller.Owner, Json(body)));
        ((int)response.StatusCode).ShouldBe(201, text);
        return json!;
    }

    private static string DsOf(string slug) => "/orgs/" + PrivateOrg + "/ds/" + slug;

    private async Task<(int Status, JsonObject? Json, HttpResponseMessage Response)> OpenAsync(JsonNode? token,
        string? password = null, string? address = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Open)
        {
            Content = Json(JsonSerializer.Serialize(new { token = token?.GetValue<string>(), password }))
        };
        if (address != null)
            request.Headers.Add("X-Test-Peer-IP", address);
        var response = await _visitor.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, JsonNode.Parse(body) as JsonObject, response);
    }

    private static string CookieOf(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ddb-link=", StringComparison.Ordinal))
            .Split(';')[0];

    private async Task<(int Status, string Body)> WithCookieAsync(string cookie, HttpMethod method, string url,
        Caller caller = Caller.Anonymous, HttpContent? content = null)
    {
        var request = Request(method, url, caller, content);
        request.Headers.Add("Cookie", cookie);
        var response = await _visitor.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonNode? SharedLinkOf(string rootEntry) => JsonNode.Parse(rootEntry)![0]!["properties"]!["sharedLink"];

    [Test]
    public async Task OpenLink_ReadsItsDataset_AndOnlyReads()
    {
        var link = await CreateLinkAsync("""{"name":"  client  ","hideDownloads":true}""");
        link["name"]!.GetValue<string>().ShouldBe("client");
        link["state"]!.GetValue<string>().ShouldBe("active");
        link["token"]!.GetValue<string>().Length.ShouldBe(32);
        link["hasPassword"]!.GetValue<bool>().ShouldBeFalse();

        var (status, answer, response) = await OpenAsync(link["token"]);

        status.ShouldBe(200);
        (await _visitor.PostAsync("https://localhost" + Open,
                Json(JsonSerializer.Serialize(new { token = link["token"]!.GetValue<string>() }))))
            .Headers.GetValues("Set-Cookie").Single().ShouldContain("secure");
        response.Headers.GetValues("Set-Cookie").Single().ShouldNotContain("secure");
        answer!.ToJsonString().ShouldBe($$"""{"state":"open","orgSlug":"{{PrivateOrg}}","dsSlug":"{{PrivateDs}}"}""");
        var header = response.Headers.GetValues("Set-Cookie").Single();
        header.ShouldContain($"path=/orgs/{PrivateOrg}/ds/{PrivateDs};");
        header.ShouldContain("httponly");
        header.ShouldContain("samesite=strict");
        header.ShouldContain("expires=");
        var cookie = CookieOf(response);

        var (read, root) = await WithCookieAsync(cookie, HttpMethod.Get, Ds);
        read.ShouldBe(200, root);
        SharedLinkOf(root)!.ToJsonString().ShouldBe("""{"hideDownloads":true,"expiresAt":null}""");

        // A signed-in user who is no member reads through it too; a member reads by the right of a member
        (await WithCookieAsync(cookie, HttpMethod.Get, Ds, Caller.Stranger)).Status.ShouldBe(200);
        var (member, memberRoot) = await WithCookieAsync(cookie, HttpMethod.Get, Ds, Caller.Reader);
        member.ShouldBe(200);
        SharedLinkOf(memberRoot).ShouldBeNull();

        (await WithCookieAsync(cookie, HttpMethod.Get, OtherDs)).Status.ShouldBe(401);
        (await WithCookieAsync(cookie, HttpMethod.Post, Ds + "/meta/set",
            content: Form(("key", "name"), ("data", "\"taken\"")))).Status.ShouldBe(401);
        (await WithCookieAsync(cookie, HttpMethod.Get, Ds + "/tasks")).Status.ShouldBe(401);
        (await WithCookieAsync(cookie, HttpMethod.Get, Links)).Status.ShouldBe(401);
        (await WithCookieAsync(cookie, HttpMethod.Get, Links, Caller.Stranger)).Status.ShouldBe(403);
        (await SendAsync(Request(HttpMethod.Get, Links, Caller.Reader))).Response.StatusCode.ShouldBe(
            System.Net.HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task Open_ChecksInItsOrder_AndTheSessionFollowsThePassword()
    {
        var link = await CreateLinkAsync("""{"password":"correct horse","hideDownloads":false}""");
        var url = Links + "/" + link["id"]!.GetValue<string>();

        var stored = await WithContextAsync(c => c.DatasetShareLinks.AsNoTracking()
            .SingleAsync(l => l.Id == Guid.Parse(link["id"]!.GetValue<string>())));
        stored.PasswordHash.ShouldNotBeNull().ShouldNotContain("correct horse");
        new PasswordHasher<User>().VerifyHashedPassword(new User(), stored.PasswordHash, "correct horse")
            .ShouldBe(PasswordVerificationResult.Success);

        foreach (var unknown in new[] { new string('x', 32), "" })
            (await OpenAsync(JsonValue.Create(unknown), "correct horse")).Status.ShouldBe(404);

        var (status, answer, response) = await OpenAsync(link["token"]);
        status.ShouldBe(200);
        answer!.ToJsonString().ShouldBe("""{"state":"password-required"}""");
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();

        (status, answer, _) = await OpenAsync(link["token"], "wrong horse");
        status.ShouldBe(400);
        answer!["errors"]!["password"]![0]!.GetValue<string>().ShouldBe("The password is not correct");

        (status, _, response) = await OpenAsync(link["token"], "correct horse");
        status.ShouldBe(200);
        var cookie = CookieOf(response);

        // A change of the name keeps the session, a change of the password ends it
        var (renamed, _, _) = await SendAsync(Request(HttpMethod.Put, url, Caller.Owner,
            Json("""{"name":"new","expiresAt":null,"hideDownloads":false,"version":1}""")));
        ((int)renamed.StatusCode).ShouldBe(200);
        (await WithCookieAsync(cookie, HttpMethod.Get, Ds)).Status.ShouldBe(200);

        var (changed, _, _) = await SendAsync(Request(HttpMethod.Put, url, Caller.Owner,
            Json("""{"name":"new","expiresAt":null,"hideDownloads":false,"version":2,"password":"another horse"}""")));
        ((int)changed.StatusCode).ShouldBe(200);
        (await WithCookieAsync(cookie, HttpMethod.Get, Ds)).Status.ShouldBe(401);

        // Deleting it twice is no error; then it is unknown
        cookie = CookieOf((await OpenAsync(link["token"], "another horse")).Response);
        for (var i = 0; i < 2; i++)
            ((int)(await SendAsync(Request(HttpMethod.Delete, url, Caller.Owner))).Response.StatusCode).ShouldBe(204);
        (await WithCookieAsync(cookie, HttpMethod.Get, Ds)).Status.ShouldBe(401);
        (await OpenAsync(link["token"], "another horse")).Status.ShouldBe(404);
    }

    [Test]
    public async Task EndedLink_Is410_BeforeThePassword_AndKeepsItsEndDate()
    {
        var link = await CreateLinkAsync(
            """{"password":"correct horse","hideDownloads":false,"expiresAt":"2999-01-02T03:04:05.1234567+02:00"}""");
        link["expiresAt"]!.GetValue<string>().ShouldBe("2999-01-02T01:04:05.123Z");

        var id = Guid.Parse(link["id"]!.GetValue<string>());
        var past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAtUtc, past)));

        (await OpenAsync(link["token"])).Status.ShouldBe(410);

        // A request may repeat the date the link has, also a past one
        var (response, body, renamed) = await SendAsync(Request(HttpMethod.Put, Links + "/" + id, Caller.Owner,
            Json("""{"name":"old","expiresAt":"2020-01-01T00:00:00","hideDownloads":false,"version":1}""")));
        ((int)response.StatusCode).ShouldBe(200, body);
        renamed!["state"]!.GetValue<string>().ShouldBe("ended");
    }

    [Test]
    public async Task TheLog_SaysWhoDidWhatToWhichLink_AndNeverTheTokenOrThePassword()
    {
        _logs.Clear();
        var link = await CreateLinkAsync("""{"password":"correct horse","hideDownloads":true}""", OtherDs + "/links");
        var id = link["id"]!.GetValue<string>();
        var token = link["token"]!.GetValue<string>();
        var url = OtherDs + "/links/" + id;

        await _visitor.GetAsync("/s/" + token + "/view/a.tif/map");
        // Another method on the page is refused with an exception, which the request log writes with its text
        (await _visitor.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/s/" + token))).StatusCode
            .ShouldBe(HttpStatusCode.NotFound);
        for (var i = 0; i < 10; i++)
            (await OpenAsync(link["token"], "wrong battery", "203.0.113.90")).Status.ShouldBe(400);
        (await OpenAsync(link["token"], "wrong battery", "203.0.113.90")).Status.ShouldBe(429);
        (await OpenAsync(link["token"], "correct horse", "203.0.113.91")).Status.ShouldBe(200);
        (await PutAsync(url, 1, expiresAt: _time.GetUtcNow().AddMinutes(1))).Status.ShouldBe(200);
        _time.Advance(TimeSpan.FromMinutes(2));
        (await OpenAsync(link["token"])).Status.ShouldBe(410);
        (await SendAsync(Request(HttpMethod.Delete, url, Caller.Owner))).Response.StatusCode
            .ShouldBe(HttpStatusCode.NoContent);

        // EF Core writes the values of its SQL parameters in debug builds only (DbProviderConfigurator)
        var records = _logs.Records
            .Where(r => !r.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            .ToList();
        var messages = records.Select(r => r.Message).ToList();
        var information = records.Where(r => r.Level == LogLevel.Information).Select(r => r.Message).ToList();
        messages.ShouldContain(m => m.Contains("/s/***/view/a.tif/map", StringComparison.Ordinal));
        foreach (var done in new[] { "created", "changed", "deleted" })
            information.ShouldContain(m => m.Contains(id, StringComparison.Ordinal) &&
                                           m.Contains(done, StringComparison.Ordinal) &&
                                           m.Contains("sharelinks-other", StringComparison.Ordinal) &&
                                           m.Contains(OwnerUser, StringComparison.Ordinal));
        foreach (var reason in new[] { "password", "limit", "ended" })
            information.ShouldContain($"Refused to open share link {id}: \"{reason}\"");
        var exceptions = records.Where(r => r.Exception != null).Select(r => r.Exception!.ToString()).ToList();
        exceptions.ShouldContain(e => e.Contains("OPTIONS /s/***", StringComparison.Ordinal));
        messages.Concat(exceptions).ShouldNotContain(m => m.Contains(token, StringComparison.Ordinal) ||
                                       m.Contains("wrong battery", StringComparison.Ordinal) ||
                                       m.Contains("correct horse", StringComparison.Ordinal));
    }

    [TestCase("""{"expiresAt":null,"hideDownloads":true,"version":1}""", "name")]
    [TestCase("""{"name":null,"hideDownloads":true,"version":1}""", "expiresAt")]
    [TestCase("""{"name":null,"expiresAt":null,"version":1}""", "hideDownloads")]
    [TestCase("""{"name":null,"expiresAt":null,"hideDownloads":null,"version":1}""", "hideDownloads")]
    [TestCase("""{"name":null,"expiresAt":null,"hideDownloads":true}""", "version")]
    [TestCase("""{"name":null,"expiresAt":null,"hideDownloads":true,"version":1,"password":"12345678","removePassword":true}""", "password")]
    [TestCase("""{"name":null,"expiresAt":"2020-01-01T00:00:00Z","hideDownloads":true,"version":1}""", "expiresAt")]
    public async Task Update_RefusedRequest_NamesTheFieldAndChangesNothing(string body, string field)
    {
        var link = await CreateLinkAsync("""{"name":"kept","hideDownloads":false}""", OtherDs + "/links");
        var url = OtherDs + "/links/" + link["id"]!.GetValue<string>();

        var (response, _, problem) = await SendAsync(Request(HttpMethod.Put, url, Caller.Owner, Json(body)));

        ((int)response.StatusCode).ShouldBe(400);
        problem!["errors"]![field].ShouldNotBeNull(problem.ToJsonString());
        var (_, list, _) = await SendAsync(Request(HttpMethod.Get, OtherDs + "/links", Caller.Owner));
        var stored = JsonNode.Parse(list)!.AsArray().Single(l => l!["id"]!.GetValue<string>() == link["id"]!.GetValue<string>())!;
        stored.ToJsonString().ShouldBe(link.ToJsonString());
        await SendAsync(Request(HttpMethod.Delete, url, Caller.Owner));
    }

    [TestCase("""{"hideDownloads":true,"password":"1234567"}""", "password")]
    [TestCase("""{"hideDownloads":true,"expiresAt":"2020-01-01T00:00:00Z"}""", "expiresAt")]
    [TestCase("""{"hideDownloads":true,"expiresAt":"10/01/2999"}""", "expiresAt")]
    [TestCase("""{"name":"x"}""", "hideDownloads")]
    [TestCase("""{"hideDownloads":true,"name":"12345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901"}""", "name")]
    [TestCase("""{"hideDownloads":true,"password":"123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789"}""", "password")]
    [TestCase("""{"password":"correct horse"}""", "token", Open)]
    [TestCase("""{"token":null}""", "token", Open)]
    [TestCase("null", "token", Open)]
    [TestCase("", "token", Open)]
    [TestCase(null, "token", Open)]
    public async Task Post_RefusedField_IsNamed(string? body, string field, string url = Links)
    {
        var (response, _, problem) = await SendAsync(Request(HttpMethod.Post, url,
            url == Open ? Caller.Anonymous : Caller.Owner, body == null ? null : Json(body)));

        ((int)response.StatusCode).ShouldBe(400);
        problem!["errors"]![field].ShouldNotBeNull(problem.ToJsonString());
    }

    [Test]
    public async Task Create_RefusesALinkThatWouldNotWork_AndThe51StLink()
    {
        var (ownerless, reason, _) = await SendAsync(Request(HttpMethod.Post, OwnerlessDs + "/links", Caller.Admin,
            Json("""{"hideDownloads":true}""")));
        ((int)ownerless.StatusCode).ShouldBe(409, reason);
        reason.ShouldContain("no active owner");

        var (unlisted, _, _) = await SendAsync(Request(HttpMethod.Post, UnlistedDs + "/links", Caller.Owner,
            Json("""{"hideDownloads":true}""")));
        ((int)unlisted.StatusCode).ShouldBe(409);

        var existing = await WithContextAsync(c => c.DatasetShareLinks.CountAsync(l => l.Dataset.Slug == PrivateDs));
        for (var i = existing; i < 50; i++)
            await CreateLinkAsync("""{"hideDownloads":true}""");
        // The ended ones count too
        var past = _time.Now.AddDays(-1);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Dataset.Slug == PrivateDs)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAtUtc, past)));

        var (full, _, _) = await SendAsync(Request(HttpMethod.Post, Links, Caller.Owner, Json("""{"hideDownloads":true}""")));
        ((int)full.StatusCode).ShouldBe(409);

        await WithContextAsync(c => c.DatasetShareLinks.ExecuteDeleteAsync());
    }

    // A PUT with every required field; the password stays unless one of the last two says otherwise
    private async Task<(int Status, JsonObject? Json)> PutAsync(string url, int version, string? name = null,
        DateTimeOffset? expiresAt = null, bool hideDownloads = false, string? password = null,
        bool removePassword = false, Caller caller = Caller.Owner)
    {
        var body = JsonSerializer.Serialize(new
        {
            name, expiresAt = expiresAt?.UtcDateTime.ToString("O"), hideDownloads, version, password, removePassword
        });
        var (response, _, json) = await SendAsync(Request(HttpMethod.Put, url, caller, Json(body)));
        return ((int)response.StatusCode, json);
    }

    private async Task<string> ListAsync(string url)
    {
        var (response, body, _) = await SendAsync(Request(HttpMethod.Get, url, Caller.Owner));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return body;
    }

    [TestCase(Caller.Anonymous, 401)]
    [TestCase(Caller.Stranger, 403)]
    [TestCase(Caller.Reader, 403)]
    [TestCase(Caller.Writer, 0)]
    public async Task Management_IsForThoseWhoMayEditTheDataset(Caller caller, int refusal)
    {
        var links = DsOf("sharelinks-editors") + "/links";
        var link = await CreateLinkAsync("""{"hideDownloads":false}""", links);
        var url = links + "/" + link["id"]!.GetValue<string>();
        var before = await ListAsync(links);

        async Task<int> Status(HttpRequestMessage request) => (int)(await SendAsync(request)).Response.StatusCode;

        (await Status(Request(HttpMethod.Get, links, caller))).ShouldBe(refusal == 0 ? 200 : refusal);
        (await Status(Request(HttpMethod.Post, links, caller, Json("""{"hideDownloads":true}"""))))
            .ShouldBe(refusal == 0 ? 201 : refusal);
        (await PutAsync(url, 1, "changed", caller: caller)).Status.ShouldBe(refusal == 0 ? 200 : refusal);
        (await Status(Request(HttpMethod.Delete, url, caller))).ShouldBe(refusal == 0 ? 204 : refusal);

        if (refusal != 0)
            (await ListAsync(links)).ShouldBe(before);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Dataset.Slug == "sharelinks-editors")
            .ExecuteDeleteAsync());
    }

    [Test]
    public async Task Management_KeepsToItsDataset_AndToTheVersionThatWasRead()
    {
        var links = DsOf("sharelinks-editors") + "/links";
        var link = await CreateLinkAsync("""{"name":"first","hideDownloads":false}""", links);
        var id = link["id"]!.GetValue<string>();
        (await PutAsync(links + "/" + id, 1, "second")).Status.ShouldBe(200);
        var stored = await ListAsync(links);

        (await PutAsync(links + "/" + id, 1, "third")).Status.ShouldBe(409);

        // Another change is saved after this one checked the version: refused too, and the other change stays
        _managerTime.OnNextRead = () => WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Id == Guid.Parse(id))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Version, 3).SetProperty(l => l.Name, "meanwhile")))
            .GetAwaiter().GetResult();
        (await PutAsync(links + "/" + id, 2, "third")).Status.ShouldBe(409);
        stored = await ListAsync(links);
        stored.ShouldContain("meanwhile");

        // Through another dataset the link does not exist
        (await PutAsync(OtherDs + "/links/" + id, 3, "third")).Status.ShouldBe(404);
        (await SendAsync(Request(HttpMethod.Delete, OtherDs + "/links/" + id, Caller.Owner))).Response.StatusCode
            .ShouldBe(HttpStatusCode.NoContent);
        (await ListAsync(links)).ShouldBe(stored);

        await SendAsync(Request(HttpMethod.Delete, links + "/" + id, Caller.Owner));
    }

    [Test]
    public async Task EveryDateOfALink_IsAnsweredInUtc()
    {
        var links = DsOf("sharelinks-sessions") + "/links";
        var link = await CreateLinkAsync("""{"hideDownloads":true,"expiresAt":"2999-01-02T03:04:05.123Z"}""", links);
        var url = links + "/" + link["id"]!.GetValue<string>();
        var cookie = CookieOf((await OpenAsync(link["token"])).Response);

        var root = (await WithCookieAsync(cookie, HttpMethod.Get, DsOf("sharelinks-sessions"))).Body;
        var listed = JsonNode.Parse(await ListAsync(links))!.AsArray()
            .Single(l => l!["id"]!.GetValue<string>() == link["id"]!.GetValue<string>())!;
        var changed = (await PutAsync(url, 1, "renamed", new DateTimeOffset(2999, 1, 2, 3, 4, 5, 123, TimeSpan.Zero))).Json!;

        new[]
        {
            SharedLinkOf(root)!["expiresAt"]!.GetValue<string>(),
            listed["expiresAt"]!.GetValue<string>(),
            listed["createdAt"]!.GetValue<string>(),
            changed["createdAt"]!.GetValue<string>()
        }.ShouldAllBe(date => date.EndsWith('Z'));

        await SendAsync(Request(HttpMethod.Delete, url, Caller.Owner));
    }

    [Test]
    public async Task AnOpenSession_FollowsTheChangesOfItsLink()
    {
        var ds = DsOf("sharelinks-sessions");
        var link = await CreateLinkAsync(
            JsonSerializer.Serialize(new
            {
                password = "correct horse", hideDownloads = false,
                expiresAt = _time.GetUtcNow().AddHours(1).UtcDateTime.ToString("O")
            }), ds + "/links");
        var url = ds + "/links/" + link["id"]!.GetValue<string>();
        var cookie = CookieOf((await OpenAsync(link["token"], "correct horse")).Response);
        async Task<int> Read() => (await WithCookieAsync(cookie, HttpMethod.Get, ds)).Status;

        // A later end date and another option keep the session, and the next request says them
        (await PutAsync(url, 1, expiresAt: _time.GetUtcNow().AddDays(30), hideDownloads: true)).Status.ShouldBe(200);
        var (status, root) = await WithCookieAsync(cookie, HttpMethod.Get, ds);
        status.ShouldBe(200);
        SharedLinkOf(root)!["hideDownloads"]!.GetValue<bool>().ShouldBeTrue();

        // The end date passes: refused, until a later one makes the link work again with the same address
        _time.Advance(TimeSpan.FromHours(2));
        (await Read()).ShouldBe(200);
        (await PutAsync(url, 2, expiresAt: _time.GetUtcNow().AddMinutes(1))).Status.ShouldBe(200);
        _time.Advance(TimeSpan.FromMinutes(1));
        (await Read()).ShouldBe(401);
        (await OpenAsync(link["token"], "correct horse")).Status.ShouldBe(410);
        (await PutAsync(url, 3, expiresAt: _time.GetUtcNow().AddDays(30))).Status.ShouldBe(200);
        (await Read()).ShouldBe(200);
        (await OpenAsync(link["token"], "correct horse")).Status.ShouldBe(200);

        // 24 hours after the link was opened the session is over, whatever the link says
        _time.Advance(TimeSpan.FromHours(22));
        (await Read()).ShouldBe(401);

        // A password removed ends the session too
        cookie = CookieOf((await OpenAsync(link["token"], "correct horse")).Response);
        (await PutAsync(url, 4, removePassword: true)).Status.ShouldBe(200);
        (await Read()).ShouldBe(401);

        // The password of an ended link changes: the sessions from before stay ended after a later end date
        cookie = CookieOf((await OpenAsync(link["token"])).Response);
        (await PutAsync(url, 5, expiresAt: _time.GetUtcNow().AddMinutes(1))).Status.ShouldBe(200);
        _time.Advance(TimeSpan.FromMinutes(2));
        (await PutAsync(url, 6, expiresAt: _time.GetUtcNow().AddMinutes(-5), password: "another horse"))
            .Status.ShouldBe(400);
        var ended = JsonNode.Parse(await ListAsync(ds + "/links"))!.AsArray()
            .Single(l => l!["id"]!.GetValue<string>() == link["id"]!.GetValue<string>())!;
        var (kept, _, _) = await SendAsync(Request(HttpMethod.Put, url, Caller.Owner, Json(JsonSerializer.Serialize(new
        {
            name = (string?)null, expiresAt = ended["expiresAt"]!.GetValue<string>(), hideDownloads = false,
            version = 6, password = "another horse"
        }))));
        kept.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PutAsync(url, 7)).Status.ShouldBe(200);
        (await Read()).ShouldBe(401);

        await SendAsync(Request(HttpMethod.Delete, url, Caller.Owner));
    }

    [Test]
    public async Task ADeactivatedOwner_StopsTheLink_AlsoForASignedInVisitor()
    {
        var ds = DsOf("sharelinks-sessions");
        var link = await CreateLinkAsync("""{"hideDownloads":false}""", ds + "/links");
        var ended = await CreateLinkAsync("""{"hideDownloads":false}""", ds + "/links");
        var past = _time.Now.AddDays(-1);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Id == Guid.Parse(ended["id"]!.GetValue<string>()))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAtUtc, past)));
        var cookie = CookieOf((await OpenAsync(link["token"])).Response);
        (await WithCookieAsync(cookie, HttpMethod.Get, ds, Caller.Stranger)).Status.ShouldBe(200);

        async Task Owner(string action) => (await SendAsync(Request(HttpMethod.Post, $"/users/{OwnerUser}/{action}",
            Caller.Admin))).Response.IsSuccessStatusCode.ShouldBeTrue();

        await Owner("disable");
        try
        {
            (await WithCookieAsync(cookie, HttpMethod.Get, ds)).Status.ShouldBe(401);
            (await WithCookieAsync(cookie, HttpMethod.Get, ds, Caller.Stranger)).Status.ShouldBe(403);
            (await OpenAsync(link["token"])).Status.ShouldBe(404);
            (await OpenAsync(ended["token"])).Status.ShouldBe(404);
            ((int)(await SendAsync(Request(HttpMethod.Post, ds + "/links", Caller.Admin,
                Json("""{"hideDownloads":false}""")))).Response.StatusCode).ShouldBe(409);
        }
        finally
        {
            await Owner("enable");
        }

        (await WithCookieAsync(cookie, HttpMethod.Get, ds, Caller.Stranger)).Status.ShouldBe(200);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Dataset.Slug == "sharelinks-sessions")
            .ExecuteDeleteAsync());
    }

    [Test]
    public async Task AnAddressWithNoAttemptsLeft_StillOpensWhatAsksForNoPassword()
    {
        const string address = "203.0.113.1";
        var links = DsOf("sharelinks-limits") + "/links";
        var guarded = await CreateLinkAsync("""{"password":"correct horse","hideDownloads":false}""", links);
        var free = await CreateLinkAsync("""{"hideDownloads":false}""", links);
        var ended = await CreateLinkAsync("""{"password":"correct horse","hideDownloads":false}""", links);
        var past = _time.Now.AddDays(-1);
        await WithContextAsync(c => c.DatasetShareLinks.Where(l => l.Id == Guid.Parse(ended["id"]!.GetValue<string>()))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAtUtc, past)));

        // A correct password does not count
        for (var i = 0; i < 12; i++)
            (await OpenAsync(guarded["token"], "correct horse", address)).Status.ShouldBe(200);
        for (var i = 0; i < 10; i++)
            (await OpenAsync(guarded["token"], "wrong horse", address)).Status.ShouldBe(400);

        var (status, answer, response) = await OpenAsync(guarded["token"], "wrong horse", address);
        status.ShouldBe(429);
        answer!["detail"]!.GetValue<string>().ShouldStartWith("Too many incorrect passwords, try again in ");
        response.Headers.RetryAfter!.Delta!.Value.ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        (await OpenAsync(guarded["token"], "correct horse", address)).Status.ShouldBe(429);

        (await OpenAsync(guarded["token"], null, address)).Json!["state"]!.GetValue<string>()
            .ShouldBe("password-required");
        (await OpenAsync(free["token"], null, address)).Status.ShouldBe(200);
        (await OpenAsync(ended["token"], "correct horse", address)).Status.ShouldBe(410);
        (await OpenAsync(JsonValue.Create(new string('x', 32)), "correct horse", address)).Status.ShouldBe(404);
    }

    [Test]
    public async Task FiftyIncorrectPasswordsFromManyAddresses_CloseTheLinkForTheHour_NotItsOpenSessions()
    {
        var ds = DsOf("sharelinks-limits");
        var link = await CreateLinkAsync("""{"password":"correct horse","hideDownloads":false}""", ds + "/links");
        var cookie = CookieOf((await OpenAsync(link["token"], "correct horse", "203.0.113.20")).Response);

        for (var i = 0; i < 50; i++)
            (await OpenAsync(link["token"], "wrong horse", "203.0.113." + (30 + i / 10))).Status.ShouldBe(400);

        (await OpenAsync(link["token"], "wrong horse", "203.0.113.40")).Status.ShouldBe(429);
        var (status, _, response) = await OpenAsync(link["token"], "correct horse", "203.0.113.41");
        status.ShouldBe(429);
        response.Headers.RetryAfter!.Delta!.Value.ShouldBe(TimeSpan.FromHours(1));
        (await WithCookieAsync(cookie, HttpMethod.Get, ds)).Status.ShouldBe(200);

        _time.Advance(TimeSpan.FromHours(1));
        (await OpenAsync(link["token"], "correct horse", "203.0.113.41")).Status.ShouldBe(200);
    }

    [Test]
    public async Task BackgroundWork_NeverReadsThroughTheLinkOfARequest()
    {
        var link = await CreateLinkAsync("""{"hideDownloads":false}""", OtherDs + "/links");
        var cookie = CookieOf((await OpenAsync(link["token"])).Response);
        using var scope = Factory.Services.CreateScope();
        var http = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Cookie = cookie;
        http.HttpContext = context;
        try
        {
            var dataset = await scope.ServiceProvider.GetRequiredService<RegistryContext>().Datasets
                .Include(d => d.Organization).SingleAsync(d => d.Slug == "sharelinks-other");

            // The request of this scope reads it through its link; a user checked outside a request does not
            (await scope.ServiceProvider.GetRequiredService<IAuthManager>().RequestAccess(dataset, AccessType.Read))
                .ShouldBeTrue();
            (await scope.ServiceProvider.GetRequiredService<IUserDatasetAccess>()
                    .CanReadAsync(UserIds[StrangerUser], PrivateOrg, "sharelinks-other", default))
                .ShouldBeFalse();
        }
        finally
        {
            http.HttpContext = null;
        }
    }

    [Test]
    public async Task RenamedAndMovedDataset_KeepsItsLinks()
    {
        var link = await CreateLinkAsync("""{"hideDownloads":false}""", DsOf("sharelinks-moving") + "/links");

        // Keeps its cookies as a browser does, each for its path
        using var browser = Factory.CreateClient();
        async Task<int> Browse(string slug) => (int)(await browser.GetAsync(DsOf(slug))).StatusCode;
        async Task OpenInBrowser() => (await browser.PostAsync(Open, Json(
            JsonSerializer.Serialize(new { token = link["token"]!.GetValue<string>() })))).EnsureSuccessStatusCode();
        await OpenInBrowser();
        (await Browse("sharelinks-moving")).ShouldBe(200);

        var (renamed, body, _) = await SendAsync(Request(HttpMethod.Post, DsOf("sharelinks-moving") + "/rename",
            Caller.Owner, Form(("slug", "sharelinks-moved"))));
        renamed.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        // The session is of the old address: the visitor opens the link again
        (await Browse("sharelinks-moved")).ShouldBe(401);
        await OpenInBrowser();
        (await Browse("sharelinks-moved")).ShouldBe(200);

        var (status, answer, response) = await OpenAsync(link["token"]);
        status.ShouldBe(200);
        answer!["dsSlug"]!.GetValue<string>().ShouldBe("sharelinks-moved");
        (await WithCookieAsync(CookieOf(response), HttpMethod.Get, DsOf("sharelinks-moved"))).Status.ShouldBe(200);

        var (moved, result, _) = await SendAsync(Request(HttpMethod.Post, "/sys/move-datasets", Caller.Admin, Json(
            JsonSerializer.Serialize(new
            {
                sourceOrgSlug = PrivateOrg, datasetSlugs = new List<string> { "sharelinks-moved" },
                destinationOrgSlug = DestinationOrg
            }))));
        moved.StatusCode.ShouldBe(HttpStatusCode.OK, result);
        JsonNode.Parse(result)![0]!["success"]!.GetValue<bool>().ShouldBeTrue(result);

        (status, answer, response) = await OpenAsync(link["token"]);
        status.ShouldBe(200);
        answer!["orgSlug"]!.GetValue<string>().ShouldBe(DestinationOrg);
        (await WithCookieAsync(CookieOf(response), HttpMethod.Get,
            $"/orgs/{DestinationOrg}/ds/sharelinks-moved")).Status.ShouldBe(200);
    }

    [Test]
    public async Task DeletedDataset_TakesItsLinksWithIt()
    {
        var ds = DsOf("sharelinks-deleted");
        var link = await CreateLinkAsync("""{"hideDownloads":false}""", ds + "/links");
        var id = Guid.Parse(link["id"]!.GetValue<string>());

        var (deleted, body, _) = await SendAsync(Request(HttpMethod.Delete, ds, Caller.Owner));
        deleted.IsSuccessStatusCode.ShouldBeTrue(body);

        (await OpenAsync(link["token"])).Status.ShouldBe(404);
        (await WithContextAsync(c => c.DatasetShareLinks.AnyAsync(l => l.Id == id))).ShouldBeFalse();
    }
}
