using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Models.Email;
using Registry.Web.Services.BuildNotifications;
using Registry.Web.Services.Brands;
using Registry.Web.Services.Email;
using Registry.Web.Services.Email.Templates;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The brands of the owner accounts and their custom subdomains through the real host: who sees a brand and when, the
/// files, the names, what a host under the base domain answers, and what a deleted user leaves.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~BrandHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class BrandHttpTests : IDisposable
{
    private const string Admin = "brand-admin";
    private const string BaseDomain = "example.test";
    private const string Main = "https://hub.example.test";
    private const string HubPage = """
        <!doctype html><html><head><title>Hub</title><meta name="hub-shell" content="hs"><link rel="icon" href="/favicon.ico"></head><body></body></html>
        """;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private readonly Commands _commands = new();
    private readonly SentEmails _email = new();

    // The internal refs of the unlisted datasets; the others are private
    private readonly HashSet<string> _unlisted = [];
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(new Dictionary<string, string>
        {
            ["AppSettings:ExternalAuthUrl"] = "https://login.example/auth",
            ["AppSettings:ExternalAuthSendsPlans"] = "true",
            ["AppSettings:ExternalUrlOverride"] = Main,
            // Invitations too, with which the log of an account is read
            ["AppSettings:ExternalAuthAcceptsEmail"] = "true",
            ["AppSettings:ExternalAccountUrl"] = "https://login.example/account",
            ["AppSettings:ExternalAccountSecret"] = new string('s', 40),
            ["AppSettings:EnableOrganizationMemberManagement"] = "true",
            ["AppSettings:EnableInvitations"] = "true",
            ["AppSettings:Sites:Enabled"] = "true",
            ["AppSettings:Sites:BaseDomain"] = BaseDomain,
            ["AppSettings:Sites:ReservedNames:0"] = "bigcorp"
        }, services =>
        {
            services.ConfigureDbContext<RegistryContext>(options => options.AddInterceptors(_commands));
            services.AddSingleton<IEmailService>(_email);
        });

        var hub = Path.Combine(_factory.RootPath, MagicStrings.SpaRoot);
        Directory.CreateDirectory(hub);
        File.WriteAllText(Path.Combine(hub, "index.html"), HubPage);
        File.WriteAllText(Path.Combine(hub, "app.js"), "app");

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, HandleCookies = false
        });
        await _factory.CreateUserAsync(Admin, isAdmin: true);

        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), Services.Adapters.SafeMetaManager.VisibilityField,
                It.IsAny<string?>()))
            .Returns((string ddbPath, string _, string? _) => _unlisted.Any(ddbPath.Contains)
                ? $$"""{"data":{{(int)Visibility.Unlisted}},"id":"v","mtime":0}"""
                : throw new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);

        // The root entry of every dataset, with a stored property that says what only the server says
        _factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
            [
                new Entry
                {
                    Path = "file://" + path.Replace('\\', '/'), Type = EntryType.DroneDB,
                    Properties = new Dictionary<string, JsonElement>
                    {
                        ["brand"] = JsonSerializer.SerializeToElement("stored")
                    }
                }
            ]);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    #region Helpers

    private sealed record Answer(HttpStatusCode Status, string Text, HttpResponseMessage Response)
    {
        public JsonNode Json => JsonNode.Parse(Text)!;
    }

    private async Task<Answer> SendAsync(HttpMethod method, string url, string? user = null, object? json = null,
        HttpContent? content = null, string? host = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        if (json != null)
            request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        if (user != null)
            request.AsUser(user, isAdmin: user == Admin);
        if (host != null)
            request.Headers.Host = host;
        if (cookie != null)
            request.Headers.Add("Cookie", cookie);

        var response = await _client.SendAsync(request);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private async Task<Answer> ExpectAsync(HttpStatusCode status, HttpMethod method, string url, string? user = null,
        object? json = null, HttpContent? content = null, string? host = null, string? cookie = null)
    {
        var answer = await SendAsync(method, url, user, json, content, host, cookie);
        answer.Status.ShouldBe(status, $"{method} {url}: {answer.Text}");
        return answer;
    }

    private static MultipartFormDataContent Upload(byte[] bytes, string contentType = "image/png")
    {
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new MultipartFormDataContent { { part, "file", "anything.png" } };
    }

    private async Task<T> WithRegistry<T>(Func<RegistryContext, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
    }

    private Task<Answer> PlanAsync(string user, bool branding = true, bool subdomain = true, bool trial = false,
        bool poweredBy = false) =>
        ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, $"/users/{user}/plan", Admin, new
        {
            plan = new { active = true, maxEditors = 5, maxViewers = 5, branding, subdomain, trial, poweredBy }
        });

    // An owner of one organization with an unlisted and a private dataset
    private async Task<string> OwnerAsync(string name)
    {
        var owner = await _factory.CreateUserAsync(name);
        await PlanAsync(name);
        await WithRegistry(context =>
        {
            var organization = Seed.Organization(context, name + "-org", ownerId: owner.Id);
            Seed.Dataset(context, organization, "private");
            _unlisted.Add(Seed.Dataset(context, organization, "open").InternalRef.ToString());
            return context.SaveChangesAsync();
        });
        return owner.Id;
    }

    // An owner with a saved brand and its logo
    private async Task<string> BrandedAsync(string name, string brandName)
    {
        var id = await OwnerAsync(name);
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand", name,
            new { name = brandName, accentColor = "#AA5500", version = 0 });
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo", name, content: Upload(Png));
        return id;
    }

    private async Task<JsonNode> BrandOfAsync(string user) =>
        (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/brand", user)).Json;

    private async Task<JsonNode?> RootBrandAsync(string user, string dataset = "open", string? cookie = null) =>
        (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, $"/orgs/{user}-org/ds/{dataset}", cookie: cookie))
            .Json.AsArray().Single()!["properties"]!["brand"];

    #endregion

    [Test]
    public async Task ABrand_IsShownToWhoeverMayRead_WhileThePlanGivesIt()
    {
        await BrandedAsync("show-owner", "Show Co");
        var saved = await BrandOfAsync("show-owner");

        var brand = (await RootBrandAsync("show-owner"))!;
        brand["name"]!.GetValue<string>().ShouldBe("Show Co");
        brand["accentColor"]!.GetValue<string>().ShouldBe("#aa5500");
        brand["poweredBy"]!.GetValue<bool>().ShouldBeFalse();
        brand["address"].ShouldBeNull();
        var logo = brand["logoUrl"]!.GetValue<string>();
        logo.ShouldStartWith($"/brands/{brand["id"]}/logo?v=");
        (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, logo)).Response.Headers.CacheControl!.MaxAge
            .ShouldNotBeNull();
        var organization = (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/orgs/show-owner-org", "show-owner"))
            .Json;
        organization["brandId"]!.ToString().ShouldBe(brand["id"]!.ToString());

        // A refused caller learns nothing
        (await SendAsync(HttpMethod.Get, "/orgs/show-owner-org/ds/private/obj/list?path=")).Text
            .ShouldNotContain("Show Co");

        // A visitor of a share link reads a private dataset, so sees the brand; the session stays on this host
        var link = (await ExpectAsync(HttpStatusCode.Created, HttpMethod.Post, "/orgs/show-owner-org/ds/private/links",
            "show-owner", new { name = "Survey", hideDownloads = false })).Json;
        var opened = await ExpectAsync(HttpStatusCode.OK, HttpMethod.Post, "/share/links/open",
            json: new { token = link["token"]!.GetValue<string>() });
        var cookie = opened.Response.Headers.GetValues("Set-Cookie").Single();
        cookie.ShouldNotContain("domain=", Case.Insensitive);
        (await RootBrandAsync("show-owner", "private", cookie.Split(';')[0]))!["name"]!.GetValue<string>()
            .ShouldBe("Show Co");

        // In a trial only the owner sees it, in the preview
        await PlanAsync("show-owner", trial: true);
        (await RootBrandAsync("show-owner")).ShouldBeNull();
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, logo);
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, logo, "show-owner");
        (await BrandOfAsync("show-owner"))["plan"]!["trial"]!.GetValue<bool>().ShouldBeTrue();

        // Lost with the plan, kept, and back with it
        await PlanAsync("show-owner", branding: false, subdomain: false, poweredBy: true);
        (await RootBrandAsync("show-owner")).ShouldBeNull();
        (await BrandOfAsync("show-owner"))["name"]!.GetValue<string>().ShouldBe("Show Co");
        await ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Put, "/brand", "show-owner",
            new { name = "Other", accentColor = "#000000", version = saved["version"]!.GetValue<int>() });
        await PlanAsync("show-owner", poweredBy: true);
        (await RootBrandAsync("show-owner"))!["poweredBy"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Test]
    public async Task TheSettings_AndTheFiles_FollowTheirRules()
    {
        await OwnerAsync("file-owner");
        await _factory.CreateUserAsync("file-nobody");
        await PlanAsync("file-nobody");

        var empty = await BrandOfAsync("file-owner");
        empty["version"]!.GetValue<int>().ShouldBe(0);
        empty["name"].ShouldBeNull();
        empty["baseDomain"]!.GetValue<string>().ShouldBe(BaseDomain);
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, "/brand/logo", "file-owner", content: Upload(Png));
        await ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Get, "/brand", "file-nobody");

        var refused = await ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/brand", "file-owner",
            new { name = "Two\nlines", accentColor = "#000000", version = 0 });
        refused.Json["errors"]!["name"].ShouldNotBeNull();
        refused = await ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/brand", "file-owner",
            new { name = "Files", accentColor = "red;}", version = 0 });
        refused.Json["errors"]!["accentColor"].ShouldNotBeNull();

        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand", "file-owner",
            new { name = "Files", accentColor = "#000000", version = 0 });
        var old = await ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Put, "/brand", "file-owner",
            new { name = "Other", accentColor = "#000000", version = 0 });
        old.Json["code"]!.GetValue<string>().ShouldBe("oldVersion");

        var svg = Encoding.UTF8.GetBytes(
            """<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"><script>alert(2)</script><rect width="1" height="1"/></svg>""");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/icon", "file-owner", content: Upload(svg));
        var icon = (await BrandOfAsync("file-owner"))["iconUrl"]!.GetValue<string>();
        var served = await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, icon, "file-owner");
        served.Response.Content.Headers.ContentType!.MediaType.ShouldBe("image/svg+xml");
        served.Response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        served.Response.Headers.TryGetValues("Content-Security-Policy", out var policy);
        (policy ?? served.Response.Content.Headers.GetValues("Content-Security-Policy")).ShouldContain("sandbox");
        served.Text.ShouldNotContain("alert");

        await ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/brand/logo", "file-owner",
            content: Upload("<html><script>alert(1)</script></html>"u8.ToArray()));
        await ExpectAsync(HttpStatusCode.RequestEntityTooLarge, HttpMethod.Put, "/brand/logo", "file-owner",
            content: Upload([.. Png, .. new byte[OwnerBrands.MaxFileBytes]]));
        await ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/brand/logo-mail", "file-owner",
            content: Upload(svg));
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, "/brand/favicon", "file-owner", content: Upload(Png));

        // The PNG of e-mails goes when its logo is replaced
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo", "file-owner", content: Upload(Png));
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo-mail", "file-owner", content: Upload(Png));
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo", "file-owner", content: Upload(Png));
        (await BrandOfAsync("file-owner"))["logoMailUrl"].ShouldBeNull();
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, "/brand/logo", "file-owner");
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, "/brand/logo", "file-owner");
        (await RootBrandAsync("file-owner")).ShouldBeNull();
    }

    [Test]
    public async Task ANameIsTakenOnce_AndHeldForAYear_WhenItIsGivenUp()
    {
        var first = await BrandedAsync("name-first", "First");
        await OwnerAsync("name-second");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand", "name-second",
            new { name = "Second", accentColor = "#000000", version = 0 });

        async Task<string> CodeAsync(string user, string name) =>
            (await ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Put, "/brand/subdomain", user, new { name }))
            .Json["code"]!.GetValue<string>();

        Task SetAsync(string user, string name) =>
            ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", user, new { name });

        (await CodeAsync("name-second", "second-site")).ShouldBe("brandIncomplete");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo", "name-second", content: Upload(Png));
        foreach (var reserved in new[] { "hub", "bigcorp" })
            (await CodeAsync("name-first", reserved)).ShouldBe("nameNotAvailable");
        var invalid = await ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/brand/subdomain", "name-first",
            new { name = "xn--acme" });
        invalid.Json["errors"]!["name"].ShouldNotBeNull();

        var before = _email.Models.OfType<SubdomainSetEmailModel>().Count();
        await SetAsync("name-first", "First-Name");
        (await BrandOfAsync("name-first"))["subdomain"]!.ToJsonString()
            .ShouldBe("""{"name":"first-name","address":"https://first-name.example.test","state":"active"}""");
        (await CodeAsync("name-second", "first-name")).ShouldBe("nameNotAvailable");
        var removal = await ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Delete, "/brand/logo", "name-first");
        removal.Json["code"]!.GetValue<string>().ShouldBe("brandIncomplete");

        // Changed: the old name stops at once, and only its owner may take it back
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/", host: "first-name.example.test");
        await SetAsync("name-first", "first-other");
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/", host: "first-name.example.test");
        (await CodeAsync("name-second", "first-name")).ShouldBe("nameNotAvailable");
        await SetAsync("name-first", "first-name");
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, "/brand/subdomain", "name-first");
        (await CodeAsync("name-second", "first-other")).ShouldBe("nameNotAvailable");
        _email.Models.OfType<SubdomainSetEmailModel>().Skip(before).Select(m => $"{m.Host} {m.Customer}").ShouldBe([
            "first-name.example.test name-first", "first-other.example.test name-first",
            "first-name.example.test name-first"
        ]);

        // A year later the name is free; the daily job forgets it
        await WithRegistry(c => c.ReleasedSubdomains.Where(r => r.OwnerId == first)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.ReleasedAtUtc, DateTime.UtcNow.AddMonths(-13))));
        await SetAsync("name-second", "first-name");
        using (var scope = _factory.Services.CreateScope())
            await ActivatorUtilities.CreateInstance<TeamCleanupService>(scope.ServiceProvider)
                .CleanupAsync(null, CancellationToken.None);
        (await WithRegistry(c => c.ReleasedSubdomains.CountAsync(r => r.OwnerId == first))).ShouldBe(0);

        await PlanAsync("name-first", trial: true);
        await ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Put, "/brand/subdomain", "name-first",
            new { name = "trial-name" });
    }

    [Test]
    public async Task AHostUnderTheBaseDomain_IsASite_ARedirect_OrNothing()
    {
        const string host = "site-name.example.test";
        const string page = "/r/site-owner-org/open/view/a%2Fb/map?x=%2F1";
        await BrandedAsync("site-owner", "A <\"&$1> Co");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/icon", "site-owner", content: Upload(Png));

        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/", host: host);
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "site-owner",
            new { name = "site-name" });

        // The page of the site: the customer's name and icon, escaped, and nothing a cache could share
        foreach (var path in new[] { "/", "/index.html", "/login", "/branding" })
        {
            var html = await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, path, host: host);
            html.Text.ShouldContain("<title>A &lt;&quot;&amp;$1&gt; Co</title>");
            html.Text.ShouldContain("og:title\" content=\"A &lt;&quot;&amp;$1&gt; Co\"");
            html.Text.ShouldContain("<meta name=\"hub-shell\" content=\"hs\">");
            html.Text.ShouldNotContain("/favicon.ico");
            html.Text.ShouldContain("<link rel=\"icon\" href=\"/brands/");
            html.Response.Headers.ETag.ShouldBeNull();
            html.Response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        }

        (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/app.js", host: host)).Text.ShouldBe("app");
        (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/")).Text.ShouldBe(HubPage);

        var features = (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/sys/features", host: host)).Json;
        features["site"]!["address"]!.GetValue<string>().ShouldBe("https://" + host);
        features["mainAddress"]!.GetValue<string>().ShouldBe(Main);
        features["hubOptions"]!["appName"]!.GetValue<string>().ShouldBe("A <\"&$1> Co");
        features["hubOptions"]!["appLogo"]!.GetValue<string>().ShouldStartWith("/brands/");
        var main = (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/sys/features")).Json;
        main["site"].ShouldBeNull();
        main["mainAddress"].ShouldBeNull();
        main["hubOptions"]!["appName"].ShouldBeNull();

        // No right to the name: the links go on to the main address
        await PlanAsync("site-owner", subdomain: false);
        var moved = await ExpectAsync(HttpStatusCode.Found, HttpMethod.Get, page, host: host);
        moved.Response.Headers.Location!.OriginalString.ShouldBe(Main + page);
        await ExpectAsync(HttpStatusCode.TemporaryRedirect, HttpMethod.Post, "/users/authenticate", host: host);
        (await BrandOfAsync("site-owner"))["subdomain"]!["state"]!.GetValue<string>().ShouldBe("noRight");
        (await RootBrandAsync("site-owner"))!["address"].ShouldBeNull();

        // A stop wins over the redirect, and stays through a change of the name
        var id = (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/sys/sites", Admin)).Json.AsArray()
            .Single(s => s!["name"]!.GetValue<string>() == "site-name")!["id"]!.GetValue<string>();
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, $"/sys/sites/{id}", Admin, new { stopped = true });
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, page, host: host);
        await PlanAsync("site-owner");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "site-owner",
            new { name = "site-renamed" });
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/", host: "site-renamed.example.test");
        (await BrandOfAsync("site-owner"))["subdomain"]!["state"]!.GetValue<string>().ShouldBe("stopped");
        await ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, $"/sys/sites/{id}", Admin, new { stopped = false });
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/", host: "site-renamed.example.test");

        await ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Get, "/sys/sites", "site-owner");
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, $"/sys/sites/{Guid.NewGuid()}", Admin,
            new { stopped = true });
        var log = (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/team/activity", "site-owner")).Json.AsArray()
            .Select(r => $"{r!["action"]} {r["actor"]} {r["target"]} {r["oldValue"]} {r["newValue"]}".TrimEnd())
            .Reverse().ToArray();
        log.ShouldBe([
            "brand.changed site-owner name  A <\"&$1> Co", "brand.changed site-owner accentColor  #aa5500",
            "brand.changed site-owner logo  logo", "brand.changed site-owner icon  icon",
            "subdomain.set site-owner site-name  site-name", $"site.stopped {Admin} site-name",
            "subdomain.set site-owner site-renamed site-name site-renamed", $"site.started {Admin} site-renamed"
        ]);
    }

    [Test]
    public async Task AbsoluteAddresses_AreTheSitesOrTheMainOne_NeverAForgedHost()
    {
        await BrandedAsync("url-owner", "Url Co");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "url-owner",
            new { name = "url-name" });

        async Task<string> CatalogAsync(string? host) =>
            (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/stac", host: host)).Json["links"]![0]!["href"]!
            .GetValue<string>();

        (await CatalogAsync("evil.example")).ShouldStartWith(Main + "/");
        (await CatalogAsync("url-name.example.test")).ShouldStartWith("https://url-name.example.test/");
        (await CatalogAsync("url-name.example.test:8080")).ShouldStartWith("https://url-name.example.test/");
        (await CatalogAsync(null)).ShouldStartWith(Main + "/");
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/stac", host: "unknown.example.test");
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/stac", host: "deep.url-name.example.test");
    }

    [Test]
    public async Task TheEmailsOfOneCustomer_WearTheirBrand()
    {
        await BrandedAsync("mail-owner", "Mail Co");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/logo-mail", "mail-owner", content: Upload(Png));
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "mail-owner",
            new { name = "mail-name" });
        await OwnerAsync("mail-other");

        async Task<EmailMessage> ComposeAsync(params string[] organizations)
        {
            using var scope = _factory.Services.CreateScope();
            var lines = organizations.Select(org => new BuildNotificationLine(org, "open", "a.tif",
                BuildOutcome.Completed, null, DateTime.UtcNow)).ToList();
            return await scope.ServiceProvider.GetRequiredService<IBuildNotificationComposer>()
                .ComposeAsync(new EmailAddress("j@example.com"), new BuildNotificationModel("J", lines));
        }

        var own = await ComposeAsync("mail-owner-org");
        own.SenderName.ShouldBe("Mail Co");
        own.Subject.ShouldStartWith("Mail Co:");
        own.HtmlBody.ShouldNotBeNull().ShouldContain("https://mail-name.example.test/brands/");
        own.HtmlBody.ShouldContain("/logo-mail?v=");
        own.TextBody.ShouldContain("https://mail-name.example.test/r/mail-owner-org/open");

        var both = await ComposeAsync("mail-owner-org", "mail-other-org");
        both.SenderName.ShouldBeNull();
        both.TextBody.ShouldContain(Main + "/");
        both.TextBody.ShouldNotContain("Mail Co");
        (await ComposeAsync("mail-owner-org", "gone-org")).SenderName.ShouldBeNull();
    }

    // Without e-mail the answer has the link to pass on: on the customer's site while there is one
    [Test]
    public async Task WithoutEmail_TheInvitationLink_IsOnTheSiteOfTheCustomer()
    {
        await BrandedAsync("link-owner", "Link Co");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "link-owner",
            new { name = "link-name" });

        async Task<string> LinkAsync(string email) =>
            (await ExpectAsync(HttpStatusCode.OK, HttpMethod.Post, "/team/invitations", "link-owner", new
            {
                emails = new[] { email },
                organizations = new[] { new { slug = "link-owner-org", permissions = 0 } }
            })).Json["results"]![0]!["acceptUrl"]!.GetValue<string>();

        _email.IsEnabled = false;
        try
        {
            (await LinkAsync("one@example.com")).ShouldStartWith("https://link-name.example.test/invite/");
            await PlanAsync("link-owner", trial: true);
            (await LinkAsync("two@example.com")).ShouldStartWith(Main + "/invite/");
        }
        finally
        {
            _email.IsEnabled = true;
        }
    }

    [Test]
    public async Task TheDeletionOfAUser_RemovesTheBrand_AndHoldsTheName()
    {
        await BrandedAsync("gone-owner", "Gone");
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "gone-owner",
            new { name = "gone-name" });
        var id = await WithRegistry(c => c.CustomerBrands.Where(b => b.Subdomain == "gone-name").Select(b => b.Id)
            .SingleAsync());
        var folder = Path.Combine(_factory.StoragePath, MagicStrings.BrandAssetsFolder, id.ToString("D"));
        Directory.Exists(folder).ShouldBeTrue();

        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Delete, "/users", Admin,
            content: new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["userName"] = "gone-owner", ["removeAccount"] = "true"
            }));

        Directory.Exists(folder).ShouldBeFalse();
        (await WithRegistry(c => c.CustomerBrands.AnyAsync(b => b.Id == id))).ShouldBeFalse();
        (await WithRegistry(c => c.ReleasedSubdomains.AnyAsync(r => r.Name == "gone-name"))).ShouldBeTrue();
        await ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/", host: "gone-name.example.test");
    }

    [Test]
    public async Task TheSites_AreReadFromMemory_AndAgainAfterAWhile()
    {
        await BrandedAsync("map-owner", "Map");
        var time = new FakeTime(DateTime.UtcNow);
        using var sites = new SiteDirectory(time, NullLogger<SiteDirectory>.Instance);
        Task<SiteEntry?> FindAsync(string name) => WithRegistry(context => sites.FindAsync(name, context));
        (await FindAsync("map-name")).ShouldBeNull();
        var read = _commands.Count;

        for (var i = 0; i < 20; i++)
            (await FindAsync($"unknown-{i}")).ShouldBeNull();
        _commands.Count.ShouldBe(read);

        // Set on this host, but this list was not told: it sees the name when it is old
        await ExpectAsync(HttpStatusCode.OK, HttpMethod.Put, "/brand/subdomain", "map-owner",
            new { name = "map-name" });
        (await FindAsync("map-name")).ShouldBeNull();
        time.Advance(SiteDirectory.MaxAge);
        (await FindAsync("map-name")).ShouldNotBeNull();
    }

    [Test]
    public async Task WithoutSites_NothingOfThemAnswers()
    {
        using var factory = new RegistryWebFactory();
        using var client = factory.CreateClient();
        await factory.CreateUserAsync("off-admin", isAdmin: true);

        foreach (var url in new[] { "/brand", "/sys/sites", $"/brands/{Guid.NewGuid()}/logo" })
        {
            using var response = await client.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, url).AsUser("off-admin", isAdmin: true));
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, url);
        }
    }

    // The e-mails the host would send, by their model
    private sealed class SentEmails : IEmailService
    {
        public List<object> Models { get; } = [];

        public bool IsEnabled { get; set; } = true;

        public Task<string?> QueueAsync<TModel>(EmailTemplate<TModel> emailTemplate, TModel model,
            IReadOnlyList<EmailAddress> recipients, CancellationToken ct = default)
        {
            Models.Add(model!);
            return Task.FromResult<string?>("job");
        }

        public Task<string?> QueueAsync(EmailMessage message, CancellationToken ct = default) =>
            Task.FromResult<string?>("job");

        public Task<bool> SendNowAsync<TModel>(EmailTemplate<TModel> emailTemplate, TModel model,
            IReadOnlyList<EmailAddress> recipients, CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> SendNowAsync(EmailMessage message, CancellationToken ct = default) => Task.FromResult(true);
    }

    // Counts the reads of the brands
    private sealed class Commands : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("CustomerBrands", StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}
