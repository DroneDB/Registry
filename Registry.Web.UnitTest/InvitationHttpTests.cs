using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Models.Email;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Teams;
using Registry.Web.Test.Support;
using Registry.Web.Utilities.Auth;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Invitations through the real host, on a server whose accounts and plans are those of a website (a fake of its sign-in
/// and account services): sending, the link, the order of the checks of an acceptance, what a failure leaves, and the
/// session of who joins.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~InvitationHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed partial class InvitationHttpTests : IDisposable
{
    private const string Admin = "invite-admin";
    private const string Password = "Website-password-1";
    private const int Viewer = 0;
    private const int Editor = 1;
    private const int OrganizationAdmin = 3;

    private static readonly string[] TwoAddresses = ["first@example.com", "second@example.com"];
    private static readonly string[] ManyAddresses =
        ["many-member@example.com", "many-new@example.com", "many-owner@example.com"];
    private static readonly string[] ManyOrganizations = ["many-a", "many-b", "many-c"];
    private static readonly string[] OneMore = ["one-more@example.com"];
    private static readonly string[] OneNew = ["many-new@example.com"];
    private static readonly string[] ManyUsers = ["many-member", "many-new"];
    private static readonly string[] ManyInvited = ["many-member@example.com", "many-new@example.com"];

    private readonly Website _website = new();
    private readonly Mailbox _mailbox = new();
    private readonly FailingSave _save = new();
    private readonly ConcurrentDictionary<Guid, Visibility> _visibilities = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private int _peer;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(new Dictionary<string, string>
        {
            ["AppSettings:ExternalAuthUrl"] = "https://site.example/auth",
            ["AppSettings:ExternalAuthSendsPlans"] = "true",
            ["AppSettings:ExternalAuthAcceptsEmail"] = "true",
            ["AppSettings:ExternalAccountUrl"] = "https://site.example/account",
            ["AppSettings:ExternalAccountSecret"] = Website.Secret,
            ["AppSettings:EnableOrganizationMemberManagement"] = "true",
            ["AppSettings:EnableInvitations"] = "true",
            ["AppSettings:PasswordPolicy:MinLength"] = "8",
            ["AppSettings:ExternalUrlOverride"] = "https://hub.example",
            ["AppSettings:Sites:Enabled"] = "true",
            ["AppSettings:Sites:BaseDomain"] = "example.test",
            ["AppSettings:Smtp:Enabled"] = "true",
            ["AppSettings:Smtp:Host"] = "mail.example",
            ["AppSettings:Smtp:FromAddress"] = "registry@example.org",
            // Everything a server can be told to log, request lines included
            ["Serilog:LevelSwitches:$controlSwitch"] = "Debug"
        }, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IEmailSender>(_mailbox));
            services.ConfigureDbContext<RegistryContext>(options => options.AddInterceptors(_save));
            // The sign-in uses the default client, the account service its own
            foreach (var name in new[] { Microsoft.Extensions.Options.Options.DefaultName, nameof(IAccountService) })
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => _website);
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await _factory.CreateUserAsync(Admin, isAdmin: true);

        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string ddbPath, string key, string? _) =>
                key == SafeMetaManager.VisibilityField &&
                Guid.TryParse(Path.GetFileName(ddbPath.TrimEnd('/', '\\')), out var internalRef) &&
                _visibilities.TryGetValue(internalRef, out var visibility)
                    ? $$"""{"data":{{(int)visibility}},"id":"v","mtime":0}"""
                    : throw new DdbException("Key not found"));
        // Every dataset has an empty index
        _factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
            [
                new Registry.Ports.DroneDB.Entry
                {
                    Path = "file://" + path.Replace('\\', '/'), Type = EntryType.DroneDB,
                    Properties = new() { ["entries"] = JsonSerializer.SerializeToElement(0) }
                }
            ]);
    }

    [SetUp]
    public void SetUp()
    {
        _website.Down = false;
        _website.Answered = null;
        _mailbox.Failure = null;
        _mailbox.Refused = null;
        _mailbox.Clear();
        _save.Fail = false;
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
        _website.Dispose();
    }

    #region Helpers

    private sealed record Answer(HttpStatusCode Status, JsonNode? Body, int? RetryAfter)
    {
        public string? Code => Body?["code"]?.GetValue<string>();

        public override string ToString() => $"{(int)Status} {Body?.ToJsonString()}";

        public Answer ShouldBe(HttpStatusCode status, string? code = null)
        {
            Status.ShouldBe(status, ToString());
            if (code != null)
                Code.ShouldBe(code, ToString());
            return this;
        }
    }

    // Every request comes from another address, so the limit of attempts of one address is in no test's way
    private async Task<Answer> SendAsync(HttpMethod method, string url, string? user = null, object? json = null,
        Dictionary<string, string>? form = null, string? bearer = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
            request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        if (form != null)
            request.Content = new FormUrlEncodedContent(form);
        if (user != null)
            request.AsUser(user, isAdmin: user == Admin);
        if (bearer != null)
            request.Headers.Authorization = new("Bearer", bearer);
        if (cookie != null)
            request.Headers.Add("Cookie", "jwtToken=" + cookie);
        var peer = Interlocked.Increment(ref _peer);
        request.FromPeer($"10.{peer / 250 % 250}.{peer % 250}.7");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, body.Length == 0 ? null : JsonNode.Parse(body),
            (int?)response.Headers.RetryAfter?.Delta?.TotalSeconds);
    }

    private Task<Answer> OpenAsync(string token) => SendAsync(HttpMethod.Post, "/invitations/open", json: new { token });

    private Task<Answer> AcceptAsync(object request, string? user = null) =>
        SendAsync(HttpMethod.Post, "/invitations/accept", user, request);

    private Task<Answer> SignInAsync(string userName, string password = Password) =>
        SendAsync(HttpMethod.Post, "/users/authenticate",
            form: new() { ["username"] = userName, ["password"] = password });

    private async Task<T> WithRegistry<T>(Func<RegistryContext, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
    }

    private async Task<T> WithUsers<T>(Func<UserManager<User>, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<UserManager<User>>());
    }

    private async Task<User> UserAsync(string userName) =>
        (await WithUsers(users => users.FindByNameAsync(userName)))!;

    private async Task PlanAsync(string user, string plan)
    {
        var answer = await SendAsync(HttpMethod.Put, $"/users/{user}/plan", Admin,
            new { plan = JsonNode.Parse(plan), maxStorageMB = 1024 });
        answer.ShouldBe(HttpStatusCode.NoContent);
    }

    private static string Team(int editors = 5, int viewers = 50) =>
        $$"""{"active":true,"name":"Professional","maxEditors":{{editors}},"maxViewers":{{viewers}}}""";

    private const string NoPlan = """{"active":false}""";

    // An owner with a team and the organizations given, each named as its slug
    private async Task<string> OwnerAsync(string name, params string[] organizations)
    {
        var owner = await _factory.CreateUserAsync(name);
        await PlanAsync(name, Team());
        await WithRegistry(context =>
        {
            foreach (var slug in organizations)
                Seed.Organization(context, slug, ownerId: owner.Id);
            return context.SaveChangesAsync();
        });
        return owner.Id;
    }

    // Invites one address and gives the token of the e-mail
    private async Task<string> InviteAsync(string caller, string email, int permissions, params string[] organizations)
    {
        _mailbox.Clear();
        var answer = await SendAsync(HttpMethod.Post, "/team/invitations", caller, new
        {
            emails = new[] { email },
            organizations = organizations.Select(slug => new { slug, permissions })
        });
        answer.ShouldBe(HttpStatusCode.OK);
        return Mailbox.TokenOf(_mailbox.Sent.Single());
    }

    private Task<string[]> MembersAsync(string organization) =>
        WithRegistry(async context =>
        {
            var rows = await context.OrganizationsUsers.Where(u => u.OrganizationSlug == organization).ToListAsync();
            var names = await WithUsers(users => users.Users.ToDictionaryAsync(u => u.Id, u => u.UserName!));
            return rows.Select(u => $"{names[u.UserId]} {(int)u.Permissions}").Order().ToArray();
        });

    private Task<int> InvitationsAsync(string organization) =>
        WithRegistry(c => c.OrganizationInvitations.CountAsync(i => i.OrganizationSlug == organization));

    private static object[] InOrganization(string slug, int permissions) => [new { slug, permissions }];

    private Task<int> ExpireAsync(string token, int days) =>
        WithRegistry(c => c.OrganizationInvitations
            .Where(i => i.TokenHash == InvitationRules.TokenHash(token))
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ExpiresAtUtc, DateTime.UtcNow.AddDays(days))));

    private Task<bool> IsDeactivatedAsync(string userName) =>
        WithUsers(async users => await users.IsInRoleAsync((await users.FindByNameAsync(userName))!,
            ApplicationDbContext.DeactivatedRoleName));

    private async Task DatasetAsync(string organization, Visibility visibility) =>
        await WithRegistry(async context =>
        {
            var org = await context.Organizations.SingleAsync(o => o.Slug == organization);
            _visibilities[Seed.Dataset(context, org, organization + "-ds").InternalRef] = visibility;
            return await context.SaveChangesAsync();
        });

    #endregion

    [Test]
    public async Task AnAcceptance_AnswersWithTheFirstCheckThatApplies()
    {
        var ownerId = await OwnerAsync("order-owner", "order-org");
        _website.Add("order-owner", "order-owner@example.com");
        var token = await InviteAsync("order-owner", "order-new@example.com", Viewer, "order-org");
        const string weak = "short";

        (await AcceptAsync(new { token = new string('x', 32), newPassword = weak })).ShouldBe(HttpStatusCode.NotFound);

        await ExpireAsync(token, -1);
        (await AcceptAsync(new { token, newPassword = weak })).ShouldBe(HttpStatusCode.Gone);
        await ExpireAsync(token, 6);

        // The owner loses the team: the link says nothing
        await PlanAsync("order-owner", Team(1, 0));
        (await AcceptAsync(new { token, newPassword = weak })).ShouldBe(HttpStatusCode.NotFound);
        (await OpenAsync(token)).ShouldBe(HttpStatusCode.NotFound);

        // No place for one more viewer: nothing is made on the website
        await PlanAsync("order-owner", Team(5, 0));
        var full = (await AcceptAsync(new { token, newPassword = weak })).ShouldBe(HttpStatusCode.Conflict, "limit");
        full.Body!["limits"]!.ToJsonString().ShouldBe("""{"maxEditors":5,"maxViewers":0,"editors":1,"viewers":1}""");
        _website.Has("order-new@example.com").ShouldBeFalse();
        await PlanAsync("order-owner", Team());

        (await AcceptAsync(new { token, newPassword = weak })).ShouldBe(HttpStatusCode.BadRequest)
            .Body!["errors"]!["newPassword"].ShouldNotBeNull();

        _website.Add("order-taken", "order-new@example.com");
        (await AcceptAsync(new { token, newPassword = Password }))
            .ShouldBe(HttpStatusCode.Conflict, "accountExists");
        _website.Remove("order-taken");

        // Another account, which has public data and no plan
        _website.Add("order-other", "order-other@example.com", NoPlan);
        var other = await _factory.CreateUserAsync("order-other");
        await WithRegistry(context =>
        {
            Seed.Organization(context, "order-own", "Own organization", ownerId: other.Id);
            return context.SaveChangesAsync();
        });
        await DatasetAsync("order-own", Visibility.Unlisted);

        (await AcceptAsync(new { token, username = "order-other", password = "wrong-password" }))
            .ShouldBe(HttpStatusCode.Unauthorized);

        _website.Down = true;
        var down = (await AcceptAsync(new { token, username = "order-other", password = Password }))
            .ShouldBe(HttpStatusCode.ServiceUnavailable);
        down.RetryAfter.ShouldNotBeNull();
        (await AcceptAsync(new { token, newPassword = Password })).ShouldBe(HttpStatusCode.ServiceUnavailable);
        _website.Down = false;

        var address = (await AcceptAsync(new { token, username = "order-other", password = Password }))
            .ShouldBe(HttpStatusCode.Conflict, "otherAddress");
        address.Body!["accountName"]!.GetValue<string>().ShouldBe("order-other");
        address.Body["accountAddress"]!.GetValue<string>().ShouldBe("order-other@example.com");

        (await AcceptAsync(new { token, username = "order-owner", password = Password, confirmAddress = true }))
            .ShouldBe(HttpStatusCode.Conflict, "ownOrganization");

        var closes = (await AcceptAsync(new
            { token, username = "order-other", password = Password, confirmAddress = true }))
            .ShouldBe(HttpStatusCode.Conflict, "closesData");
        closes.Body!["organizations"]!.ToJsonString().ShouldBe("""["Own organization"]""");

        // Nothing was written by any of it
        (await MembersAsync("order-org")).ShouldBeEmpty();
        (await InvitationsAsync("order-org")).ShouldBe(1);
        (await UserAsync("order-other")).Metadata.ShouldBeEmpty();
        const string ownData = "/orgs/order-own/ds/order-own-ds";
        (await SendAsync(HttpMethod.Get, ownData)).ShouldBe(HttpStatusCode.OK);

        (await AcceptAsync(new
            { token, username = "order-other", password = Password, confirmAddress = true, confirmClose = true }))
            .ShouldBe(HttpStatusCode.OK);
        // The account has no plan now: its unlisted data is closed for visitors, as the page said
        (await SendAsync(HttpMethod.Get, ownData)).ShouldBe(HttpStatusCode.Unauthorized);
        (await MembersAsync("order-org")).ShouldBe(["order-other 0"]);
        (await InvitationsAsync("order-org")).ShouldBe(0);
        (await WithRegistry(c => c.AccountActivities
            .Where(a => a.OwnerId == ownerId && a.Action == ActivityActions.InvitationAccepted)
            .Select(a => $"{a.ActorName} {a.Target} {a.OrganizationSlug}").ToArrayAsync()))
            .ShouldBe(["order-other order-new@example.com order-org"]);
    }

    [Test]
    public async Task TheInvitationOfACustomer_WearsTheirBrand_WhileThePlanGivesIt()
    {
        const string branded =
            """{"active":true,"maxEditors":5,"maxViewers":50,"branding":true,"subdomain":true,"poweredBy":true}""";
        const string trial =
            """{"active":true,"trial":true,"maxEditors":5,"maxViewers":50,"branding":true,"subdomain":true}""";
        const string site = "https://acme-invite.example.test";

        await OwnerAsync("brand-owner", "brand-a", "brand-b");
        await OwnerAsync("brand-other");
        await PlanAsync("brand-owner", branded);
        (await SendAsync(HttpMethod.Put, "/brand", "brand-owner",
            new { name = "Acme Surveys", accentColor = "#0f766e", version = 0 })).ShouldBe(HttpStatusCode.OK);
        await UploadAsync("brand-owner", "logo");
        await UploadAsync("brand-owner", "logo-mail");
        (await SendAsync(HttpMethod.Put, "/brand/subdomain", "brand-owner", new { name = "acme-invite" }))
            .ShouldBe(HttpStatusCode.OK);

        var token = await InviteAsync("brand-owner", "brand-new@example.com", Viewer, "brand-a", "brand-b");

        var mail = _mailbox.Sent.Single();
        mail.SenderName.ShouldBe("Acme Surveys");
        mail.Subject.ShouldBe("Acme Surveys invites you");
        mail.TextBody.ShouldContain($"brand-owner of Acme Surveys invites you");
        mail.TextBody.ShouldContain($"{site}/invite/{token}");
        mail.HtmlBody.ShouldNotBeNull().ShouldContain($"{site}/brands/");
        mail.HtmlBody.ShouldContain("/logo-mail?v=");
        mail.HtmlBody.ShouldNotContain("Sent by");

        var opened = (await OpenAsync(token)).ShouldBe(HttpStatusCode.OK).Body!;
        opened["customer"]!.GetValue<string>().ShouldBe("Acme Surveys");
        opened["brand"]!["name"]!.GetValue<string>().ShouldBe("Acme Surveys");
        opened["brand"]!["address"]!.GetValue<string>().ShouldBe(site);
        opened["brand"]!["logoUrl"]!.GetValue<string>().ShouldStartWith("/brands/");

        // In a trial, and after the plan lost branding: the installation's e-mail, link and page
        foreach (var plan in new[] { trial, Team() })
        {
            await PlanAsync("brand-owner", plan);
            var other = await InviteAsync("brand-owner", "brand-new@example.com", Viewer, "brand-a");

            mail = _mailbox.Sent.Single();
            mail.SenderName.ShouldBeNull();
            mail.TextBody.ShouldContain($"https://hub.example/invite/{other}");
            mail.TextBody.ShouldNotContain("Acme");
            mail.HtmlBody.ShouldNotBeNull().ShouldContain("Sent by");
            opened = (await OpenAsync(other)).ShouldBe(HttpStatusCode.OK).Body!;
            opened["customer"]!.GetValue<string>().ShouldBe("brand-a");
            opened["brand"].ShouldBeNull();
        }

        // Organizations of one link that got two owners since are nobody's brand
        await PlanAsync("brand-owner", branded);
        token = await InviteAsync("brand-owner", "brand-two@example.com", Viewer, "brand-a", "brand-b");
        var newOwner = (await UserAsync("brand-other")).Id;
        await WithRegistry(c => c.Organizations.Where(o => o.Slug == "brand-b")
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.OwnerId, newOwner)));
        opened = (await OpenAsync(token)).ShouldBe(HttpStatusCode.OK).Body!;
        opened["customer"]!.GetValue<string>().ShouldBe("brand-a and brand-b");
        opened["brand"].ShouldBeNull();
    }

    private async Task UploadAsync(string user, string file)
    {
        var part = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1]);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/brand/{file}")
        {
            Content = new MultipartFormDataContent { { part, "file", "logo.png" } }
        };
        using var response = await _client.SendAsync(request.AsUser(user));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task ANewAccount_GetsAFreeName_JoinsAsAGuest_AndSignsInAgain()
    {
        await OwnerAsync("guest-owner", "guest-a", "guest-b");
        // "john" is a user here whom the website does not know; "john2" is an account of the website only
        var john = await _factory.CreateUserAsync("john");
        _website.Add("john2", "somebody@example.com");
        var token = await InviteAsync("guest-owner", "John@Example.org", Viewer, "guest-b", "guest-a");

        var opened = (await OpenAsync(token)).ShouldBe(HttpStatusCode.OK).Body!;
        opened.ToJsonString().ShouldBe(
            """{"email":"john@example.org","customer":"guest-a and guest-b","invitedBy":"guest-owner","organizations":[{"name":"guest-a","permissions":0},{"name":"guest-b","permissions":0}],"brand":null,"signIn":"website"}""");

        var joined = (await AcceptAsync(new { token, newPassword = Password })).ShouldBe(HttpStatusCode.OK).Body!;

        joined["username"]!.GetValue<string>().ShouldBe("john3");
        joined["organizations"]!.ToJsonString().ShouldBe("""["guest-a","guest-b"]""");
        joined["expires"].ShouldNotBeNull();
        var me = (await SendAsync(HttpMethod.Get, "/users/me", bearer: joined["token"]!.GetValue<string>()))
            .ShouldBe(HttpStatusCode.OK).Body!;
        me["account"]!.ToJsonString().ShouldBe(
            """{"service":false,"team":false,"branding":false,"guest":true,"ownsOrganizations":false}""");
        var user = await UserAsync("john3");
        user.Email.ShouldBe("john@example.org");
        (await WithRegistry(c => c.Organizations.AnyAsync(o => o.OwnerId == user.Id))).ShouldBeFalse();
        (await WithRegistry(c => c.OrganizationsUsers.AnyAsync(u => u.UserId == john.Id))).ShouldBeFalse();
        (await MembersAsync("guest-a")).ShouldBe(["john3 0"]);
        (await AcceptAsync(new { token, newPassword = Password })).ShouldBe(HttpStatusCode.NotFound);

        var again = (await SignInAsync("john@example.org")).ShouldBe(HttpStatusCode.OK).Body!;
        var session = again["token"]!.GetValue<string>();
        (await SendAsync(HttpMethod.Post, "/users/authenticate/refresh", bearer: session))
            .ShouldBe(HttpStatusCode.OK);

        // Removed from everything: the session is not renewed and there is no sign-in any more
        (await SendAsync(HttpMethod.Delete, "/team/people/john3", "guest-owner")).ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(HttpMethod.Post, "/users/authenticate/refresh", bearer: session))
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInAsync("john3")).ShouldBe(HttpStatusCode.PaymentRequired);
    }

    [Test]
    public async Task WhenTheMembershipsCannotBeWritten_NothingStays_AndTheSameLinkWorksLater()
    {
        await OwnerAsync("fail-owner", "fail-org", "fail-own-a", "fail-own-b");
        // A user from before the plans: nothing stored, and public data of their own
        _website.Add("fail-old", "fail-old@example.com", NoPlan);
        var old = await _factory.CreateUserAsync("fail-old");
        // A user whom the end of a trial deactivated, with a plan stored since
        _website.Add("fail-off", "fail-off@example.com", NoPlan);
        await _factory.CreateUserAsync("fail-off");
        await PlanAsync("fail-off", NoPlan);
        (await SendAsync(HttpMethod.Post, "/users/fail-off/disable", Admin)).ShouldBe(HttpStatusCode.NoContent);
        // A customer whose plan is over on the website, which could not send that yet
        _website.Add("fail-plan", "fail-plan@example.com", NoPlan);
        await _factory.CreateUserAsync("fail-plan");
        await PlanAsync("fail-plan", Team());
        var customer = (await UserAsync("fail-plan")).Metadata;
        await WithRegistry(context => context.Organizations.Where(o => o.Slug == "fail-own-a")
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.OwnerId, old.Id)));
        await DatasetAsync("fail-own-a", Visibility.Public);

        var first = await InviteAsync("fail-owner", "fail-old@example.com", Editor, "fail-org");
        var second = await InviteAsync("fail-owner", "fail-off@example.com", Editor, "fail-org");
        object OfOld() => new { token = first, username = "fail-old", password = Password, confirmClose = true };
        object OfOff() => new { token = second, username = "fail-off", password = Password };
        var third = await InviteAsync("fail-owner", "fail-plan@example.com", Editor, "fail-org");
        object OfPlan() => new { token = third, username = "fail-plan", password = Password };

        _save.Fail = true;
        (await AcceptAsync(OfOld())).ShouldBe(HttpStatusCode.InternalServerError);
        (await AcceptAsync(OfOff())).ShouldBe(HttpStatusCode.InternalServerError);
        (await AcceptAsync(OfPlan())).ShouldBe(HttpStatusCode.InternalServerError);

        (await MembersAsync("fail-org")).ShouldBeEmpty();
        (await InvitationsAsync("fail-org")).ShouldBe(3);
        (await UserAsync("fail-old")).Metadata.ShouldBeEmpty();
        var restored = (await UserAsync("fail-plan")).Metadata;
        restored.Keys.ShouldBe(customer.Keys, ignoreOrder: true);
        AccountPlan.Stored(restored).ShouldBe(AccountPlan.Stored(customer));
        (await IsDeactivatedAsync("fail-off")).ShouldBeTrue();

        _save.Fail = false;
        (await AcceptAsync(OfOld())).ShouldBe(HttpStatusCode.OK);
        (await AcceptAsync(OfOff())).ShouldBe(HttpStatusCode.OK);
        (await AcceptAsync(OfPlan())).ShouldBe(HttpStatusCode.OK);
        (await MembersAsync("fail-org")).ShouldBe(["fail-off 1", "fail-old 1", "fail-plan 1"]);
        AccountPlan.Stored((await UserAsync("fail-plan")).Metadata).State.ShouldBe(PlanState.None);
        (await UserAsync("fail-old")).Metadata.ShouldContainKey("plan");
        (await IsDeactivatedAsync("fail-off")).ShouldBeFalse();
    }

    [Test]
    public async Task ASession_AcceptsWithItsStoredPlan_AndTheCookieAloneDoesNot()
    {
        await OwnerAsync("session-owner", "session-org");
        _website.Add("session-user", "session-user@example.com", Team());
        await _factory.CreateUserAsync("session-user");
        var token = await InviteAsync("session-owner", "session-user@example.com", Editor, "session-org");

        (await AcceptAsync(new { token })).ShouldBe(HttpStatusCode.Unauthorized);
        var unknown = (await AcceptAsync(new { token }, "session-user"))
            .ShouldBe(HttpStatusCode.Conflict, "signInNeeded");
        unknown.Body!["accountName"]!.GetValue<string>().ShouldBe("session-user");

        var jwt = (await SignInAsync("session-user")).ShouldBe(HttpStatusCode.OK).Body!["token"]!.GetValue<string>();
        (await SendAsync(HttpMethod.Post, "/invitations/accept", json: new { token }, cookie: jwt))
            .ShouldBe(HttpStatusCode.Unauthorized);

        var plan = (await UserAsync("session-user")).Metadata["plan"].ToString();
        _website.Down = true;
        (await SendAsync(HttpMethod.Post, "/invitations/accept", json: new { token }, bearer: jwt))
            .ShouldBe(HttpStatusCode.OK);

        (await UserAsync("session-user")).Metadata["plan"].ToString().ShouldBe(plan);
        (await MembersAsync("session-org")).ShouldBe(["session-user 1"]);
    }

    [Test]
    public async Task APlanSentWhileAnAcceptanceRuns_IsNotReplacedByTheOlderAnswer()
    {
        await OwnerAsync("sent-owner", "sent-org");
        _website.Add("sent-user", "sent-user@example.com", NoPlan);
        await _factory.CreateUserAsync("sent-user");
        await PlanAsync("sent-user", NoPlan);
        var token = await InviteAsync("sent-owner", "sent-user@example.com", Viewer, "sent-org");

        _website.Answered = () => PlanAsync("sent-user", Team());
        (await AcceptAsync(new { token, username = "sent-user", password = Password })).ShouldBe(HttpStatusCode.OK);

        (await MembersAsync("sent-org")).ShouldBe(["sent-user 0"]);
        AccountPlan.Stored((await UserAsync("sent-user")).Metadata).State.ShouldBe(PlanState.Active);
    }

    [Test]
    public async Task ADeactivatedSession_AndABlockedAccount_AreRefused()
    {
        await OwnerAsync("blocked-owner", "blocked-org");
        _website.Add("blocked-user", "blocked-user@example.com", blocked: true);
        await _factory.CreateUserAsync("blocked-user");
        await PlanAsync("blocked-user", Team());
        var token = await InviteAsync("blocked-owner", "blocked-user@example.com", Editor, "blocked-org");

        (await AcceptAsync(new { token, username = "blocked-user", password = Password }))
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Post, "/users/blocked-user/disable", Admin)).ShouldBe(HttpStatusCode.NoContent);
        (await AcceptAsync(new { token }, "blocked-user")).ShouldBe(HttpStatusCode.Unauthorized);

        (await MembersAsync("blocked-org")).ShouldBeEmpty();
        (await IsDeactivatedAsync("blocked-user")).ShouldBeTrue();
    }

    [Test]
    public async Task OfAcceptancesOfOneLinkAtTheSameTime_OneJoins()
    {
        await OwnerAsync("twice-owner", "twice-org");
        _website.Add("twice-user", "twice-user@example.com");
        var token = await InviteAsync("twice-owner", "twice-user@example.com", Editor, "twice-org");

        var answers = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => AcceptAsync(new { token, username = "twice-user", password = Password })));

        answers.Count(a => a.Status == HttpStatusCode.OK).ShouldBe(1, string.Join("\n", answers.AsEnumerable()));
        (await MembersAsync("twice-org")).ShouldBe(["twice-user 1"]);
    }

    [Test]
    public async Task SendingAgain_ReplacesTheLinkOfOneInvitation_WithinItsLimits()
    {
        var ownerId = await OwnerAsync("again-owner", "again-a", "again-b");
        var token = await InviteAsync("again-owner", "again@example.com", Viewer, "again-a", "again-b");
        var id = await WithRegistry(c => c.OrganizationInvitations.Where(i => i.OrganizationSlug == "again-a")
            .Select(i => i.Id).SingleAsync());
        var url = $"/team/invitations/{id}/send";

        var early = (await SendAsync(HttpMethod.Post, url, "again-owner")).ShouldBe(HttpStatusCode.TooManyRequests);
        early.RetryAfter!.Value.ShouldBeInRange(1, 300);

        _mailbox.Clear();
        for (var resend = 1; resend <= InvitationRules.MaxResends; resend++)
        {
            await WithRegistry(c => c.OrganizationInvitations.Where(i => i.Id == id).ExecuteUpdateAsync(set =>
                set.SetProperty(i => i.SentAtUtc, DateTime.UtcNow.AddMinutes(-6))));
            var sent = (await SendAsync(HttpMethod.Post, url, "again-owner")).ShouldBe(HttpStatusCode.OK).Body!;
            sent["sendCount"]!.GetValue<int>().ShouldBe(resend + 1);
            sent["sentAt"].ShouldNotBeNull();
            // The link goes to the invited address only
            sent["acceptUrl"].ShouldBeNull();
        }

        (await SendAsync(HttpMethod.Post, url, "again-owner")).ShouldBe(HttpStatusCode.TooManyRequests);

        var latest = Mailbox.TokenOf(_mailbox.Sent[^1]);
        (await OpenAsync(token)).ShouldBe(HttpStatusCode.OK).Body!["organizations"]!.ToJsonString()
            .ShouldBe("""[{"name":"again-b","permissions":0}]""");
        (await OpenAsync(latest)).ShouldBe(HttpStatusCode.OK).Body!["customer"]!.GetValue<string>().ShouldBe("again-a");
        (await OpenAsync(Mailbox.TokenOf(_mailbox.Sent[0]))).ShouldBe(HttpStatusCode.NotFound);

        // One address got its six e-mails: a new invitation is no way around it, for this organization or another, and
        // another address is not concerned
        Task<Answer> Invite(params string[] emails) => SendAsync(HttpMethod.Post, "/team/invitations", "again-owner",
            new { emails, organizations = InOrganization("again-b", Viewer) });
        (await SendAsync(HttpMethod.Delete, $"/team/invitations/{id}", "again-owner"))
            .ShouldBe(HttpStatusCode.NoContent);
        _mailbox.Clear();
        (await Invite("Again@example.com", "again-other@example.com")).ShouldBe(HttpStatusCode.TooManyRequests)
            .Body!["detail"]!.GetValue<string>().ShouldContain("again@example.com");
        _mailbox.Sent.ShouldBeEmpty();
        (await Invite("again-other@example.com")).ShouldBe(HttpStatusCode.OK);

        // The limit of one day counts e-mails, not invitations
        await WithRegistry(context =>
        {
            for (var i = 0; i < InvitationRules.MaxEmailsPerWindow; i++)
                context.AccountActivities.Add(new AccountActivity
                {
                    OwnerId = ownerId, AtUtc = DateTime.UtcNow, ActorName = "a", Target = "t",
                    Action = ActivityActions.InvitationSent, Details = $$"""{"emailId":"mail-{{i}}"}"""
                });
            return context.SaveChangesAsync();
        });
        _mailbox.Clear();
        var over = await SendAsync(HttpMethod.Post, "/team/invitations", "again-owner", new
            { emails = OneMore, organizations = InOrganization("again-a", Viewer) });
        over.ShouldBe(HttpStatusCode.TooManyRequests);
        _mailbox.Sent.ShouldBeEmpty();
        (await InvitationsAsync("again-a")).ShouldBe(0);
    }

    [Test]
    public async Task WhenTheMailServerCannotTakeThem_TheInvitationsStay_AsNotSent()
    {
        await OwnerAsync("mail-owner", "mail-org");
        _mailbox.Failure = new TransientEmailDeliveryException("down");

        var answer = (await SendAsync(HttpMethod.Post, "/team/invitations", "mail-owner", new
        {
            emails = TwoAddresses, organizations = InOrganization("mail-org", Viewer)
        })).ShouldBe(HttpStatusCode.OK);

        answer.Body!["results"]!.ToJsonString().ShouldBe(
            """[{"email":"first@example.com","organization":"mail-org","result":"invited","sent":false},{"email":"second@example.com","organization":"mail-org","result":"invited","sent":false}]""");
        _mailbox.Attempts.ShouldBe(1);
        var listed = (await SendAsync(HttpMethod.Get, "/orgs/mail-org/invitations", "mail-owner"))
            .ShouldBe(HttpStatusCode.OK).Body!;
        listed["invitations"]!.AsArray().Count.ShouldBe(2);
        listed["invitations"]![0]!["sentAt"].ShouldBeNull();
        listed["limits"]!["viewers"]!.GetValue<int>().ShouldBe(2);

        _mailbox.Failure = null;
        var again = (await SendAsync(HttpMethod.Post, $"/team/invitations/{listed["invitations"]![0]!["id"]}/send",
            "mail-owner")).ShouldBe(HttpStatusCode.OK);
        again.Body!["sentAt"].ShouldNotBeNull();
    }

    // The limits are for what people get. The records of the log stay
    [Test]
    public async Task AnEmailThatDidNotGoOut_CountsForNoLimit([Values] bool refused)
    {
        var organization = refused ? "uncounted-refused" : "uncounted-down";
        var owner = organization + "-owner";
        var ownerId = await OwnerAsync(owner, organization);
        _mailbox.Failure = new TransientEmailDeliveryException("not now") { RefusedThisEmail = refused };
        Task<Answer> Invite() => SendAsync(HttpMethod.Post, "/team/invitations", owner,
            new { emails = OneMore, organizations = InOrganization(organization, Viewer) });

        for (var i = 0; i < InvitationRules.MaxEmailsPerAddress; i++)
            (await Invite()).ShouldBe(HttpStatusCode.OK).Body!["results"]![0]!["sent"]!.GetValue<bool>().ShouldBeFalse();

        (await WithRegistry(context => new AccountActivityLog(context, TimeProvider.System)
            .EmailsSinceAsync(ownerId, DateTime.UtcNow.AddDays(-1)))).ShouldBeEmpty();
        _mailbox.Failure = null;
        (await Invite()).ShouldBe(HttpStatusCode.OK).Body!["results"]![0]!["sent"]!.GetValue<bool>().ShouldBeTrue();
        _mailbox.Sent.ShouldHaveSingleItem();
        var log = (await SendAsync(HttpMethod.Get, "/team/activity", owner)).ShouldBe(HttpStatusCode.OK).Body!.AsArray();
        log.Count.ShouldBe(InvitationRules.MaxEmailsPerAddress + 1);
        log.ShouldAllBe(r => r!["newValue"]!.GetValue<string>() == "0");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task WhenTheMailServerRefusesOneAddress_TheOthersGetTheirEmail(bool forNow)
    {
        var organization = forNow ? "refuse-now" : "refuse-ever";
        await OwnerAsync(organization + "-owner", organization);
        _mailbox.Refused = "first@example.com";
        _mailbox.Failure = forNow
            ? new TransientEmailDeliveryException("450 greylisted") { RefusedThisEmail = true }
            : new EmailDeliveryException("550 no such mailbox") { RefusedThisEmail = true };

        var answer = (await SendAsync(HttpMethod.Post, "/team/invitations", organization + "-owner", new
        {
            emails = TwoAddresses, organizations = InOrganization(organization, Viewer)
        })).ShouldBe(HttpStatusCode.OK);

        answer.Body!["results"]!.AsArray().Select(r => r!["sent"]!.GetValue<bool>()).ShouldBe([false, true]);
        _mailbox.Sent.ShouldHaveSingleItem().To[0].Address.ShouldBe("second@example.com");
    }

    [Test]
    public async Task OneRequest_SendsOneEmailForEachAddress_AndLeavesTheMembersAsTheyAre()
    {
        await OwnerAsync("many-owner", "many-a", "many-b", "many-c");
        await _factory.CreateUserAsync("many-member");
        (await SendAsync(HttpMethod.Post, "/orgs/many-a/members", Admin,
            new { userName = "many-member", permissions = Viewer })).ShouldBe(HttpStatusCode.NoContent);

        var answer = (await SendAsync(HttpMethod.Post, "/team/invitations", "many-owner", new
        {
            emails = ManyAddresses,
            organizations = ManyOrganizations.Select(slug => new { slug, permissions = Editor })
        })).ShouldBe(HttpStatusCode.OK);

        answer.Body!["results"]!.AsArray()
            .Select(r => $"{r!["email"]!.GetValue<string>().Split('@')[0]} {r["organization"]} {r["result"]} {r["sent"]}")
            .ShouldBe([
                "many-member many-a alreadyMember false", "many-member many-b invited true",
                "many-member many-c invited true", "many-new many-a invited true", "many-new many-b invited true",
                "many-new many-c invited true", "many-owner many-a alreadyMember false",
                "many-owner many-b alreadyMember false", "many-owner many-c alreadyMember false"
            ]);
        _mailbox.Sent.Count.ShouldBe(2);
        var email = _mailbox.Sent.Single(m => m.To[0].Address == "many-new@example.com");
        email.Subject.ShouldBe("many-a and 2 other organizations invites you");
        email.HtmlBody.ShouldNotBeNull().ShouldContain("<strong>many-owner</strong> invites you to these organizations:");
        email.HtmlBody.ShouldContain("View, upload and edit");
        email.HtmlBody.ShouldContain($"https://hub.example/invite/{Mailbox.TokenOf(email)}");
        (await MembersAsync("many-a")).ShouldBe(["many-member 0"]);
        var team = (await SendAsync(HttpMethod.Get, "/team/people", "many-owner")).ShouldBe(HttpStatusCode.OK).Body!;
        team["invitations"]!.AsArray().Count.ShouldBe(5);

        // A second invitation replaces the first, with a new link
        var replaced = (await SendAsync(HttpMethod.Post, "/team/invitations", "many-owner", new
            { emails = OneNew, organizations = InOrganization("many-a", Viewer) }))
            .ShouldBe(HttpStatusCode.OK);
        replaced.Body!["results"]![0]!["result"]!.GetValue<string>().ShouldBe("replaced");
        (await OpenAsync(Mailbox.TokenOf(email))).Body!["organizations"]!.AsArray().Count.ShouldBe(2);
        (await InvitationsAsync("many-a")).ShouldBe(1);
        (await SendAsync(HttpMethod.Get, "/team/activity", "many-owner")).Body!.AsArray()
            .Count(r => r!["action"]!.GetValue<string>() == ActivityActions.InvitationSent).ShouldBe(6);

        // A member added by name has nothing left to accept
        await _factory.CreateUserAsync("many-new");
        (await SendAsync(HttpMethod.Post, "/orgs/many-b/members", Admin,
            new { userName = "many-new", permissions = Editor })).ShouldBe(HttpStatusCode.NoContent);
        (await InvitationsAsync("many-b")).ShouldBe(1);

        (await SendAsync(HttpMethod.Get, "/users/memberships", "many-owner")).ShouldBe(HttpStatusCode.Forbidden);
        var memberships = (await SendAsync(HttpMethod.Get, "/users/memberships", Admin))
            .ShouldBe(HttpStatusCode.OK).Body!;
        memberships["users"]!.AsArray().Select(u => u!.GetValue<string>())
            .Where(u => u.StartsWith("many-", StringComparison.Ordinal)).ShouldBe(ManyUsers);
        memberships["invited"]!.AsArray().Select(u => u!.GetValue<string>())
            .Where(u => u.StartsWith("many-", StringComparison.Ordinal))
            .ShouldBe(ManyInvited);
    }

    [Test]
    public async Task TheInvitations_AreForWhoManagesTheMembers_OfOrganizationsOfOneOwnerWithATeam()
    {
        await OwnerAsync("rights-owner", "rights-org");
        await OwnerAsync("rights-second", "rights-second-org");
        await _factory.CreateUserAsync("rights-admin");
        await _factory.CreateUserAsync("rights-editor");
        foreach (var (name, level) in new[] { ("rights-admin", OrganizationAdmin), ("rights-editor", Editor) })
            (await SendAsync(HttpMethod.Post, "/orgs/rights-org/members", Admin,
                new { userName = name, permissions = level })).ShouldBe(HttpStatusCode.NoContent);

        Task<Answer> Invite(string? caller, string email, params string[] slugs) => SendAsync(HttpMethod.Post,
            "/team/invitations", caller, new
            {
                emails = new[] { email }, organizations = slugs.Select(slug => new { slug, permissions = Viewer })
            });

        (await Invite(null, "r@example.com", "rights-org")).ShouldBe(HttpStatusCode.Unauthorized);
        (await Invite("rights-editor", "r@example.com", "rights-org")).ShouldBe(HttpStatusCode.Forbidden);
        (await Invite("rights-admin", "r@example.com", "rights-second-org")).ShouldBe(HttpStatusCode.Forbidden);
        (await Invite(Admin, "r@example.com", "rights-org", "rights-second-org"))
            .ShouldBe(HttpStatusCode.Conflict, "differentOwners");
        (await Invite(Admin, "r@example.com", MagicStrings.PublicOrganizationSlug)).ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(HttpMethod.Post, "/team/invitations", "rights-owner",
                new { emails = OneMore, organizations = new object?[] { null } }))
            .ShouldBe(HttpStatusCode.BadRequest);
        (await Invite("rights-owner", "not an address", "rights-org")).ShouldBe(HttpStatusCode.BadRequest)
            .Body!["errors"]!["emails[0]"].ShouldNotBeNull();
        (await Invite("rights-admin", "r@example.com", "rights-org")).ShouldBe(HttpStatusCode.OK);

        var id = await WithRegistry(c => c.OrganizationInvitations.Where(i => i.Email == "r@example.com")
            .Select(i => i.Id).SingleAsync());
        var url = $"/team/invitations/{id}";
        (await SendAsync(HttpMethod.Put, url, "rights-editor", new { permissions = Editor }))
            .ShouldBe(HttpStatusCode.Forbidden);
        await PlanAsync("rights-owner", Team(3, 1));
        (await SendAsync(HttpMethod.Put, url, "rights-admin", new { permissions = Editor }))
            .ShouldBe(HttpStatusCode.Conflict, "limit");
        await PlanAsync("rights-owner", Team());
        (await SendAsync(HttpMethod.Put, url, "rights-admin", new { permissions = Editor }))
            .ShouldBe(HttpStatusCode.OK).Body!["permissions"]!.GetValue<int>().ShouldBe(Editor);

        await PlanAsync("rights-owner", Team(1, 0));
        (await Invite("rights-owner", "late@example.com", "rights-org")).ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, "/orgs/rights-org/invitations", "rights-owner"))
            .ShouldBe(HttpStatusCode.Forbidden);

        // A removal always works, and cancelling what is gone is done already
        (await SendAsync(HttpMethod.Delete, url, "rights-editor")).ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Delete, url, "rights-owner")).ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(HttpMethod.Delete, url, "rights-owner")).ShouldBe(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task TheLog_HasNeitherTheTokenNorThePassword()
    {
        await OwnerAsync("quiet-owner", "quiet-org");
        var token = await InviteAsync("quiet-owner", "quiet@example.com", Viewer, "quiet-org");
        const string password = "Never-in-a-log-77";
        // The page, which a host without a built Hub cannot serve: the error names the path
        await SendAsync(HttpMethod.Get, $"/invite/{token}");
        (await SendAsync(HttpMethod.Post, $"/invite/{token}")).ShouldBe(HttpStatusCode.NotFound);
        (await AcceptAsync(new { token, newPassword = password })).ShouldBe(HttpStatusCode.OK);

        var logs = new StringBuilder();
        foreach (var file in Directory.GetFiles(Path.Combine(_factory.RootPath, "logs")))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            logs.Append(await new StreamReader(stream).ReadToEndAsync());
        }

        var log = logs.ToString();
        log.ShouldContain("accepted by user");
        log.ShouldContain("/invite/***");
        log.ShouldNotContain(token);
        log.ShouldNotContain(password);
    }

    // The sign-in and account services of the website
    private sealed class Website : HttpMessageHandler
    {
        public const string Secret = "a-shared-secret-of-forty-characters-long";

        private sealed record Account(string Email, string Password, string Plan, bool Blocked);

        private readonly ConcurrentDictionary<string, Account> _accounts = new(StringComparer.OrdinalIgnoreCase);

        public bool Down { get; set; }

        /// <summary>Runs when the answer to a sign-in is made and has not arrived yet.</summary>
        public Func<Task>? Answered { get; set; }

        public void Add(string userName, string email, string plan = NoPlan, bool blocked = false) =>
            _accounts[userName] = new Account(email, InvitationHttpTests.Password, plan, blocked);

        public void Remove(string userName) => _accounts.TryRemove(userName, out _);

        public bool Has(string email) =>
            _accounts.Values.Any(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                .ToDictionary(field => field.Key, field => field.Value.ToString());
            if (Down)
                return Json(HttpStatusCode.ServiceUnavailable, new { });

            if (request.RequestUri!.AbsolutePath == "/account")
                return Create(form);

            var answer = SignIn(form);
            if (Answered != null)
                await Answered();
            return answer;
        }

        private HttpResponseMessage Create(Dictionary<string, string> form)
        {
            if (form["secret"] != Secret)
                return Json(HttpStatusCode.Unauthorized, new { });
            if (Has(form["email"]))
                return Json(HttpStatusCode.Conflict, new { code = "emailExists" });

            var account = new Account(form["email"], form["password"], NoPlan, false);
            return _accounts.TryAdd(form["username"], account)
                ? Json(HttpStatusCode.Created, new { username = form["username"] })
                : Json(HttpStatusCode.Conflict, new { code = "usernameExists" });
        }

        private HttpResponseMessage SignIn(Dictionary<string, string> form)
        {
            var typed = form.GetValueOrDefault("username", "");
            var found = _accounts.FirstOrDefault(a => string.Equals(a.Key, typed, StringComparison.OrdinalIgnoreCase));
            var byEmail = found.Key == null;
            if (byEmail)
                found = _accounts.FirstOrDefault(a =>
                    string.Equals(a.Value.Email, typed, StringComparison.OrdinalIgnoreCase));

            if (found.Key == null || found.Value.Password != form.GetValueOrDefault("password"))
                return Json(HttpStatusCode.Unauthorized, new { });
            if (found.Value.Blocked)
                return Json(HttpStatusCode.Forbidden, new { });

            var answer = new JsonObject
            {
                ["username"] = found.Key,
                ["email"] = found.Value.Email,
                ["maxStorageMB"] = 1024,
                ["plan"] = JsonNode.Parse(found.Value.Plan)
            };
            if (byEmail)
                answer["matchedBy"] = "email";
            return Json(HttpStatusCode.OK, answer);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed partial class Mailbox : IEmailSender
    {
        private readonly ConcurrentQueue<EmailMessage> _sent = new();
        private int _attempts;

        public Exception? Failure { get; set; }

        /// <summary>The one address <see cref="Failure"/> is about; null for every e-mail.</summary>
        public string? Refused { get; set; }

        public List<EmailMessage> Sent => [.. _sent];

        public int Attempts => _attempts;

        public void Clear()
        {
            _sent.Clear();
            _attempts = 0;
        }

        public static string TokenOf(EmailMessage message) => Link().Match(message.TextBody).Groups[1].Value;

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (Failure != null && (Refused == null || message.To[0].Address == Refused))
                throw Failure;

            _sent.Enqueue(message);
            return Task.CompletedTask;
        }

        [GeneratedRegex("/invite/([A-Za-z0-9]+)")]
        private static partial Regex Link();
    }

    // Stands for a database that fails at the save that writes a membership
    private sealed class FailingSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Fail && eventData.Context!.ChangeTracker.Entries<OrganizationUser>().Any(e => e.State == EntityState.Added)
                ? throw new InvalidOperationException("The database failed")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

/// <summary>
/// Invitations on a server with its own accounts and without e-mail: the caller gets the link, and whoever accepts
/// makes a local account or signs in with one. And the ways in which invitations are not offered.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~InvitationLocalHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class InvitationLocalHttpTests
{
    private static readonly string[] LocalAddresses = ["local-known@example.com", "local-new@example.com"];

    private static Dictionary<string, string> Settings(bool invitations) => new()
    {
        ["AppSettings:EnableOrganizationMemberManagement"] = "true",
        ["AppSettings:EnableInvitations"] = invitations ? "true" : "false"
    };

    private static async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpClient client, HttpMethod method,
        string url, string? user = null, object? json = null, bool isAdmin = false)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
            request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        if (user != null)
            request.AsUser(user, isAdmin);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonNode.Parse(body));
    }

    [Test]
    public async Task WithoutEmail_TheLinkIsInTheAnswer_AndAnAccountIsMadeOrUsed()
    {
        await using var factory = new RegistryWebFactory(Settings(true));
        using var client = factory.CreateClient();
        var owner = await factory.CreateUserAsync("local-owner");
        await factory.CreateUserAsync("local-known");
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            Seed.Organization(context, "local-org", "Local Org", ownerId: owner.Id);
            await context.SaveChangesAsync();
        }

        var invited = await SendAsync(client, HttpMethod.Post, "/team/invitations", "local-owner", new
        {
            emails = LocalAddresses, organizations = new[] { new { slug = "local-org", permissions = 1 } }
        });
        invited.Status.ShouldBe(HttpStatusCode.OK, invited.Body?.ToJsonString());
        var tokens = invited.Body!["results"]!.AsArray().Select(r =>
        {
            r!["sent"]!.GetValue<bool>().ShouldBeFalse();
            var link = r["acceptUrl"]!.GetValue<string>();
            link.ShouldContain("/invite/");
            return link[(link.LastIndexOf('/') + 1)..];
        }).ToList();

        var opened = await SendAsync(client, HttpMethod.Post, "/invitations/open", json: new { token = tokens[1] });
        opened.Body!["signIn"]!.GetValue<string>().ShouldBe("local");
        opened.Body["customer"]!.GetValue<string>().ShouldBe("Local Org");

        // An address with an account leads to the sign-in, which takes the address here
        var exists = await SendAsync(client, HttpMethod.Post, "/invitations/accept",
            json: new { token = tokens[0], newPassword = "Another-password-1" });
        exists.Body!["code"]!.GetValue<string>().ShouldBe("accountExists", exists.Body.ToJsonString());
        var signedIn = await SendAsync(client, HttpMethod.Post, "/invitations/accept",
            json: new { token = tokens[0], username = "local-known@example.com", password = "Password1234" });
        signedIn.Status.ShouldBe(HttpStatusCode.OK, signedIn.Body?.ToJsonString());
        signedIn.Body!["username"]!.GetValue<string>().ShouldBe("local-known");

        var made = await SendAsync(client, HttpMethod.Post, "/invitations/accept",
            json: new { token = tokens[1], newPassword = "Another-password-1" });
        made.Status.ShouldBe(HttpStatusCode.OK, made.Body?.ToJsonString());
        made.Body!["username"]!.GetValue<string>().ShouldBe("localnew");
        using var check = factory.Services.CreateScope();
        var users = check.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = (await users.FindByNameAsync("localnew"))!;
        user.Email.ShouldBe("local-new@example.com");
        (await users.CheckPasswordAsync(user, "Another-password-1")).ShouldBeTrue();
    }

    [Test]
    public async Task WithInvitationsOff_TheyAreNotThere_AndTheMembershipsStillAre()
    {
        await using var factory = new RegistryWebFactory(Settings(false));
        using var client = factory.CreateClient();
        var admin = RegistryWebFactory.AdminUserName;

        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Post, "/invitations/open"), (HttpMethod.Post, "/invitations/accept"),
                     (HttpMethod.Post, "/team/invitations"), (HttpMethod.Get, "/team/people"),
                     (HttpMethod.Get, "/orgs/public/invitations")
                 })
            (await SendAsync(client, method, url, admin, new { token = "t" }, true)).Status
                .ShouldBe(HttpStatusCode.NotFound, url);

        (await SendAsync(client, HttpMethod.Get, "/users/memberships", admin, isAdmin: true)).Status
            .ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task WithADirectory_NoAccountIsMade_AndAnActiveOneOfItJoins()
    {
        var settings = Settings(true);
        settings["AppSettings:LdapSettings:Enabled"] = "true";
        settings["AppSettings:LdapSettings:Server"] = "directory.invalid";
        settings["AppSettings:LdapSettings:BaseDn"] = "dc=example,dc=org";
        // The directory, which accepts everybody
        var directory = new Mock<ILoginManager>();
        directory.Setup(d => d.Capabilities).Returns(AuthProviderCapabilities.External);
        directory.Setup(d => d.CheckAccess(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string name, string _) => new LoginResultDto
            {
                Success = true, UserName = name, Metadata = new() { ["email"] = "person@example.org" }
            });
        await using var factory = new RegistryWebFactory(settings,
            services => services.Replace(ServiceDescriptor.Singleton(directory.Object)));
        using var client = factory.CreateClient();
        var owner = await factory.CreateUserAsync("ldap-owner");
        const string token = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            Seed.Organization(context, "ldap-org", ownerId: owner.Id);
            context.OrganizationInvitations.Add(new OrganizationInvitation
            {
                Id = Guid.NewGuid(), OrganizationSlug = "ldap-org", Email = "person@example.org",
                TokenHash = InvitationRules.TokenHash(token), InvitedBy = "ldap-owner", SendCount = 1,
                CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddDays(7)
            });
            await context.SaveChangesAsync();
        }

        var opened = await SendAsync(client, HttpMethod.Post, "/invitations/open", json: new { token });
        opened.Body!["signIn"]!.GetValue<string>().ShouldBe("directory", opened.Body.ToJsonString());

        var refused = await SendAsync(client, HttpMethod.Post, "/invitations/accept",
            json: new { token, newPassword = "Another-password-1" });
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body?.ToJsonString());

        // An account of the directory joins, but not one that is deactivated here: the directory knows nothing of that
        await factory.CreateUserAsync("ldap-off");
        await factory.CreateUserAsync("ldap-person");
        await factory.CreateUserAsync("ldap-admin", isAdmin: true);
        (await SendAsync(client, HttpMethod.Post, "/users/ldap-off/disable", "ldap-admin", isAdmin: true)).Status.ShouldBe(HttpStatusCode.NoContent);

        async Task<HttpStatusCode> Accept(string username) => (await SendAsync(client, HttpMethod.Post,
            "/invitations/accept", json: new { token, username, password = "Directory-password-1" })).Status;
        async Task<string[]> Members()
        {
            using var scope = factory.Services.CreateScope();
            var ids = await scope.ServiceProvider.GetRequiredService<RegistryContext>().OrganizationsUsers
                .Where(u => u.OrganizationSlug == "ldap-org").Select(u => u.UserId).ToListAsync();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            return await users.Users.Where(u => ids.Contains(u.Id)).Select(u => u.UserName!).ToArrayAsync();
        }

        (await Accept("ldap-off")).ShouldBe(HttpStatusCode.Unauthorized);
        (await Members()).ShouldBeEmpty();
        (await Accept("ldap-person")).ShouldBe(HttpStatusCode.OK);
        (await Members()).ShouldBe(["ldap-person"]);
    }
}
