using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Teams;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The people of an owner account through the real host: the limits of the plan on the member routes, the People page,
/// the log of the account and its deletion.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TeamHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TeamHttpTests : IDisposable
{
    private const string Admin = "team-admin";
    private const int Viewer = 0;
    private const int Editor = 1;
    private const int OrganizationAdmin = 3;

    private readonly Commands _commands = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(new Dictionary<string, string>
        {
            ["AppSettings:ExternalAuthUrl"] = "https://login.example/auth",
            ["AppSettings:ExternalAuthSendsPlans"] = "true",
            ["AppSettings:ExternalAuthAcceptsEmail"] = "true",
            ["AppSettings:ExternalAccountUrl"] = "https://login.example/account",
            ["AppSettings:ExternalAccountSecret"] = new string('s', 40),
            ["AppSettings:EnableOrganizationMemberManagement"] = "true",
            ["AppSettings:EnableInvitations"] = "true"
        }, services => services.ConfigureDbContext<RegistryContext>(options => options.AddInterceptors(_commands)));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await _factory.CreateUserAsync(Admin, isAdmin: true);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    #region Helpers

    private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(HttpMethod method, string url, string? user,
        object? json = null, Dictionary<string, string>? form = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
            request.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(json), Encoding.UTF8,
                "application/json");
        if (form != null)
            request.Content = new FormUrlEncodedContent(form);
        if (user != null)
            request.AsUser(user, isAdmin: user == Admin);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonNode.Parse(body));
    }

    private async Task<JsonNode> GetAsync(string url, string user)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, url, user);
        status.ShouldBe(HttpStatusCode.OK, body?.ToJsonString());
        return body!;
    }

    private async Task<T> WithRegistry<T>(Func<RegistryContext, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
    }

    // An owner with a plan of so many editors and viewers, and the organizations given
    private async Task<string> OwnerAsync(string name, int editors, int viewers, params string[] organizations)
    {
        var owner = await _factory.CreateUserAsync(name);
        await PlanAsync(name, editors, viewers);
        await WithRegistry(context =>
        {
            foreach (var slug in organizations)
                Seed.Organization(context, slug, ownerId: owner.Id);
            return context.SaveChangesAsync();
        });
        return owner.Id;
    }

    private async Task PlanAsync(string user, int editors, int viewers)
    {
        var (status, body) = await SendAsync(HttpMethod.Put, $"/users/{user}/plan", Admin,
            new { plan = new { active = true, maxEditors = editors, maxViewers = viewers }, maxStorageMB = 1024 });
        status.ShouldBe(HttpStatusCode.NoContent, body?.ToJsonString());
    }

    private async Task<string[]> UsersAsync(params string[] names)
    {
        foreach (var name in names)
            await _factory.CreateUserAsync(name);
        return names;
    }

    private Task<(HttpStatusCode Status, JsonNode? Body)> AddAsync(string organization, string user, int permissions,
        string caller = Admin) =>
        SendAsync(HttpMethod.Post, $"/users/{user}/orgs", caller, new { orgSlug = organization, permissions });

    private async Task InviteAsync(string organization, string email, int permissions, bool ended = false) =>
        await WithRegistry(context =>
        {
            var now = DateTime.UtcNow;
            context.OrganizationInvitations.Add(new OrganizationInvitation
            {
                Id = Guid.NewGuid(), OrganizationSlug = organization, Email = email,
                Permissions = (OrganizationPermissions)permissions, TokenHash = new string('a', 64),
                InvitedBy = "somebody", CreatedAtUtc = now.AddDays(-8), SentAtUtc = now.AddDays(-8), SendCount = 1,
                ExpiresAtUtc = ended ? now.AddDays(-1) : now.AddDays(6)
            });
            return context.SaveChangesAsync();
        });

    // The records as "action target organization old new", oldest first
    private async Task<string[]> LogAsync(string url, string user) =>
        (await GetAsync(url, user)).AsArray()
        .Select(r => $"{r!["action"]} {r["target"]} {r["organization"]} {r["oldValue"]} {r["newValue"]}".TrimEnd())
        .Reverse().ToArray();

    private static void ShouldBeTheLimit((HttpStatusCode Status, JsonNode? Body) answer, string limits)
    {
        answer.Status.ShouldBe(HttpStatusCode.Conflict, answer.Body?.ToJsonString());
        answer.Body!["code"]!.GetValue<string>().ShouldBe("limit");
        answer.Body["limits"]!.ToJsonString().ShouldBe(limits);
    }

    #endregion

    [Test]
    public async Task TheLimitsOfTheOwner_HoldForTheAdministratorToo_AndALowerLevelAlwaysWorks()
    {
        await OwnerAsync("limit-owner", 2, 1, "limit-org");
        await UsersAsync("limit-u1", "limit-u2", "limit-u3");

        (await AddAsync("limit-org", "limit-u1", Editor)).Status.ShouldBe(HttpStatusCode.OK);
        ShouldBeTheLimit(await AddAsync("limit-org", "limit-u2", Editor),
            """{"maxEditors":2,"maxViewers":1,"editors":2,"viewers":0}""");
        (await AddAsync("limit-org", "limit-u2", Viewer)).Status.ShouldBe(HttpStatusCode.OK);

        var full = """{"maxEditors":2,"maxViewers":1,"editors":2,"viewers":1}""";
        ShouldBeTheLimit(await AddAsync("limit-org", "limit-u3", Viewer), full);
        ShouldBeTheLimit(await SendAsync(HttpMethod.Put, "/orgs/limit-org/members/limit-u2", "limit-owner",
            new { permissions = Editor }), full);
        ShouldBeTheLimit(await SendAsync(HttpMethod.Put, "/users/limit-u2/orgs/limit-org", Admin,
            new { permissions = Editor }), full);

        // The viewers are full, and the editor becomes one all the same
        (await SendAsync(HttpMethod.Put, "/orgs/limit-org/members/limit-u1", "limit-owner",
            new { permissions = Viewer })).Status.ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(HttpMethod.Delete, "/orgs/limit-org/members/limit-u2", "limit-owner")).Status
            .ShouldBe(HttpStatusCode.NoContent);

        // By user name, only an administrator adds where people are invited by address
        var byOwner = await SendAsync(HttpMethod.Post, "/orgs/limit-org/members", "limit-owner",
            new { userName = "limit-u3", permissions = Editor });
        byOwner.Status.ShouldBe(HttpStatusCode.Forbidden, byOwner.Body?.ToJsonString());
        (await SendAsync(HttpMethod.Post, "/orgs/limit-org/members", Admin,
            new { userName = "limit-u3", permissions = Editor })).Status.ShouldBe(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task OfTenRequestsForTheLastPlace_OneSucceeds()
    {
        await OwnerAsync("race-owner", 2, 0, "race-org");
        var users = await UsersAsync(Enumerable.Range(0, 10).Select(i => $"race-u{i}").ToArray());

        var answers = await Task.WhenAll(users.Select(user => AddAsync("race-org", user, Editor)));

        answers.Count(a => a.Status == HttpStatusCode.OK).ShouldBe(1);
        answers.Count(a => a.Status == HttpStatusCode.Conflict).ShouldBe(9);
        (await WithRegistry(c => c.OrganizationsUsers.CountAsync(u => u.OrganizationSlug == "race-org"))).ShouldBe(1);
    }

    [Test]
    public async Task ThePeopleOfAnOwner_AreEachListedOnce_WithTheInvitations()
    {
        await OwnerAsync("people-owner", 3, 2, "people-a", "people-b", "people-c");
        await UsersAsync("people-member");
        foreach (var organization in new[] { "people-a", "people-b", "people-c" })
            (await AddAsync(organization, "people-member", Viewer)).Status.ShouldBe(HttpStatusCode.OK);
        // A viewer with an editor invitation counts as an editor; an ended invitation counts for nothing
        await InviteAsync("people-a", "people-member@example.com", Editor);
        await InviteAsync("people-b", "people-new@example.com", Viewer);
        await InviteAsync("people-c", "people-late@example.com", Editor, ended: true);

        var team = await GetAsync("/team/people", "people-owner");

        team["limits"]!.ToJsonString().ShouldBe("""{"maxEditors":3,"maxViewers":2,"editors":2,"viewers":1}""");
        team["people"]!.AsArray().Select(p => $"{p!["userName"]} {p["isOwner"]} {p["isEditor"]} " +
                                              $"{p["organizations"]!.AsArray().Count}").ShouldBe(
            ["people-owner true true 0", "people-member false true 3"]);
        team["invitations"]!.AsArray().Select(i => $"{i!["email"]} {i["state"]}").ShouldBe(
            ["people-late@example.com ended", "people-member@example.com open", "people-new@example.com open"]);
        team["organizations"]!.AsArray().Count.ShouldBe(3);
        (await GetAsync("/orgs/people-a/members", "people-owner"))[0]!["isEditor"]!.GetValue<bool>().ShouldBeTrue();

        (await SendAsync(HttpMethod.Delete, "/team/people/people-member", "people-owner")).Status
            .ShouldBe(HttpStatusCode.NoContent);
        (await GetAsync("/team/people", "people-owner"))["people"]!.AsArray().Count.ShouldBe(1);
        (await SendAsync(HttpMethod.Delete, "/team/people/people-member", "people-owner")).Status
            .ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(HttpMethod.Delete, "/team/people/people-nobody", "people-owner")).Status
            .ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(HttpMethod.Delete, "/team/people/people-owner", "people-owner")).Status
            .ShouldBe(HttpStatusCode.BadRequest);
        (await LogAsync("/team/activity", "people-owner")).Count(r => r.StartsWith("member.removed", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Test]
    public async Task ThePeoplePages_AreForAnOwnerWithATeam()
    {
        await OwnerAsync("basic-owner", 1, 0, "basic-org");
        await UsersAsync("team-less");

        foreach (var url in new[] { "/team/people", "/team/activity" })
        {
            (await SendAsync(HttpMethod.Get, url, null)).Status.ShouldBe(HttpStatusCode.Unauthorized, url);
            (await SendAsync(HttpMethod.Get, url, "team-less")).Status.ShouldBe(HttpStatusCode.Forbidden, url);
            (await SendAsync(HttpMethod.Get, url, "basic-owner")).Status.ShouldBe(HttpStatusCode.Forbidden, url);
        }
    }

    [TestCase(1)]
    [TestCase(50)]
    public async Task ThePeoplePage_MakesTheSameQueries_WhateverTheOrganizations(int organizations)
    {
        var owner = $"cost{organizations}-owner";
        var slugs = Enumerable.Range(0, organizations).Select(i => $"cost{organizations}-org-{i:D2}").ToArray();
        await OwnerAsync(owner, 100, 100, slugs);
        await UsersAsync($"cost{organizations}-u");
        foreach (var slug in slugs)
        {
            (await AddAsync(slug, $"cost{organizations}-u", Viewer)).Status.ShouldBe(HttpStatusCode.OK);
            await InviteAsync(slug, $"cost{organizations}@example.com", Viewer);
        }

        _commands.Count = 0;
        await GetAsync("/team/people", owner);

        // The owner check, the organizations, the members and the invitations
        _commands.Count.ShouldBe(4);
    }

    [Test]
    public async Task TheLog_TellsEachChange_ToTheOwnerAndToTheAdministratorsOfTheOrganization()
    {
        await OwnerAsync("log-owner", 5, 5, "log-a", "log-b");
        await UsersAsync("log-admin", "log-user");
        await AddAsync("log-a", "log-admin", OrganizationAdmin);
        await AddAsync("log-b", "log-user", Viewer);
        await SendAsync(HttpMethod.Put, "/orgs/log-b/members/log-user", "log-owner", new { permissions = Editor });
        await SendAsync(HttpMethod.Delete, "/orgs/log-b/members/log-user", "log-owner");

        (await LogAsync("/team/activity", "log-owner")).ShouldBe([
            $"member.added log-admin log-a  {OrganizationAdmin}", "member.added log-user log-b  0",
            "member.changed log-user log-b 0 1", "member.removed log-user log-b 1"
        ]);
        (await LogAsync("/orgs/log-a/activity", "log-admin")).ShouldBe([$"member.added log-admin log-a  {OrganizationAdmin}"]);
        (await SendAsync(HttpMethod.Get, "/orgs/log-b/activity", "log-admin")).Status
            .ShouldBe(HttpStatusCode.Forbidden);

        var newest = (await GetAsync("/team/activity?limit=1", "log-owner"))[0]!;
        newest["actor"]!.GetValue<string>().ShouldBe("log-owner");
        newest["at"]!.GetValue<string>().ShouldEndWith("Z");
        (await GetAsync($"/team/activity?before={newest["id"]}", "log-owner")).AsArray().Count.ShouldBe(3);
        (await SendAsync(HttpMethod.Get, "/team/activity?limit=101", "log-owner")).Status
            .ShouldBe(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task TheLog_KeepsTheNamesOfWhatIsDeleted_AndAReusedSlugShowsNoneOfIt()
    {
        await OwnerAsync("past-owner", 5, 5, "past-org", "past-other");
        await OwnerAsync("next-owner", 5, 5);
        await UsersAsync("past-user");
        await AddAsync("past-org", "past-user", Editor);

        var deleted = await SendAsync(HttpMethod.Delete, "/users", Admin,
            form: new() { ["userName"] = "past-user", ["removeAccount"] = "true" });
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Body?.ToJsonString());
        (await SendAsync(HttpMethod.Delete, "/orgs/past-org", "past-owner")).Status
            .ShouldBe(HttpStatusCode.NoContent);
        var created = await SendAsync(HttpMethod.Post, "/orgs", "next-owner",
            form: new() { ["slug"] = "past-org", ["name"] = "past-org" });
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body?.ToJsonString());

        (await LogAsync("/team/activity", "past-owner")).ShouldBe(
            ["member.added past-user past-org  1", "member.removed past-user past-org 1"]);
        (await LogAsync("/orgs/past-org/activity", "next-owner")).ShouldBeEmpty();
        (await LogAsync("/team/activity", "next-owner")).ShouldBeEmpty();
    }

    [Test]
    public async Task ATransferAndAMerge_KeepThePeople_AndTheEarlierRecordsStayWhereTheyWere()
    {
        await OwnerAsync("from-owner", 5, 5, "moved-org", "merged-org", "kept-org");
        var next = await OwnerAsync("to-owner", 1, 0);
        await UsersAsync("moved-user");
        await AddAsync("moved-org", "moved-user", Editor);
        await AddAsync("merged-org", "moved-user", Viewer);
        await InviteAsync("merged-org", "coming@example.com", Editor);

        var merged = await SendAsync(HttpMethod.Post, "/sys/merge-organizations", Admin,
            new { sourceOrgSlug = "merged-org", destinationOrgSlug = "moved-org", deleteSourceOrganization = true });
        merged.Status.ShouldBe(HttpStatusCode.OK, merged.Body?.ToJsonString());
        (await WithRegistry(c => c.OrganizationInvitations.Where(i => i.Email == "coming@example.com")
            .Select(i => i.OrganizationSlug).ToArrayAsync())).ShouldBe(["moved-org"]);

        // The new owner has a plan of one editor: the people stay, over the limit
        await WithRegistry(c => c.Organizations.Where(o => o.Slug == "moved-org")
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.OwnerId, next)));
        await PlanAsync("to-owner", 2, 0);
        var team = await GetAsync("/team/people", "to-owner");
        team["limits"]!.ToJsonString().ShouldBe("""{"maxEditors":2,"maxViewers":0,"editors":3,"viewers":0}""");

        (await LogAsync("/team/activity", "from-owner")).Length.ShouldBe(2);
        (await LogAsync("/orgs/moved-org/activity", "to-owner")).ShouldBeEmpty();
    }

    [Test]
    public async Task TheDailyJob_DeletesRecordsOlderThanTwoYears_AndInvitationsLongEnded()
    {
        await OwnerAsync("old-owner", 5, 5, "old-org");
        await InviteAsync("old-org", "recent@example.com", Viewer, ended: true);
        await InviteAsync("old-org", "forgotten@example.com", Viewer, ended: true);
        await WithRegistry(c => c.OrganizationInvitations.Where(i => i.Email == "forgotten@example.com")
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ExpiresAtUtc, DateTime.UtcNow.AddDays(-31))));

        var now = DateTime.UtcNow;
        await WithRegistry(context =>
        {
            foreach (var (target, at) in new[] { ("kept", now.AddMonths(-23)), ("gone", now.AddMonths(-25)) })
                context.AccountActivities.Add(new AccountActivity
                {
                    OwnerId = "job-owner", AtUtc = at, ActorName = "a", Action = ActivityActions.MemberAdded,
                    Target = target
                });
            return context.SaveChangesAsync();
        });

        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TeamCleanupService>().CleanupAsync(null, CancellationToken.None);

        (await WithRegistry(c => c.AccountActivities.Where(a => a.OwnerId == "job-owner").Select(a => a.Target)
            .ToArrayAsync())).ShouldBe(["kept"]);
        (await WithRegistry(c => c.OrganizationInvitations.Where(i => i.OrganizationSlug == "old-org")
            .Select(i => i.Email).ToArrayAsync())).ShouldBe(["recent@example.com"]);
    }

    // The queries of the registry database, the only one that holds organizations and people
    private sealed class Commands : DbCommandInterceptor
    {
        private int _count;

        public int Count
        {
            get => _count;
            set => _count = value;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

/// <summary>
/// With every new setting off, members are written as before, with no limit, and the <c>public</c> organization, which
/// is nobody's account, has no log.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TeamDefaultSettingsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TeamDefaultSettingsHttpTests
{
    [Test]
    public async Task AMemberOfThePublicOrganization_IsAddedWithoutALimitOrARecord()
    {
        await using var factory = new RegistryWebFactory();
        using var client = factory.CreateClient();
        await factory.CreateUserAsync("public-member");

        using var add = new HttpRequestMessage(HttpMethod.Post, "/users/public-member/orgs")
        {
            Content = new StringContent("""{"orgSlug":"public","permissions":1}""", Encoding.UTF8, "application/json")
        };
        add.AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var added = await client.SendAsync(add);
        added.StatusCode.ShouldBe(HttpStatusCode.OK, await added.Content.ReadAsStringAsync());

        using var list = new HttpRequestMessage(HttpMethod.Get, "/orgs/public/members");
        list.AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);
        using var members = await client.SendAsync(list);
        JsonNode.Parse(await members.Content.ReadAsStringAsync())![0]!["isEditor"]!.GetValue<bool>().ShouldBeTrue();

        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<RegistryContext>().AccountActivities.CountAsync()).ShouldBe(0);
    }
}
