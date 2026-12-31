using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Identity;
using Registry.Web.Data.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The plan of an owner through the whole application: what it opens to the owner, to a member, to a signed-in stranger
/// and to a visitor, on the datasets, the lists, the STAC catalog, a new share and the digest of a job, and that a change
/// of plan is seen by the next request. The sign-in itself is in <see cref="ExternalSignInEmailTests"/>.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PlanAccessHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class PlanAccessHttpTests : IDisposable
{
    private const string Admin = "plan-admin";
    private const string Owner = "plan-owner";
    private const string Member = "plan-member";
    private const string Stranger = "plan-stranger";
    private const string Org = "plan-org";
    private const string PrivateDs = "plan-private";
    private const string PublicDs = "plan-public";
    private const string PrivateUrl = "/orgs/" + Org + "/ds/" + PrivateDs;
    private const string PublicUrl = "/orgs/" + Org + "/ds/" + PublicDs;

    private const string Professional = """{"active":true,"name":"Professional","maxEditors":5,"maxViewers":50,"branding":true}""";
    private const string Basic = """{"active":true,"name":"Basic","maxEditors":1,"maxViewers":0}""";
    private const string NoPlan = """{"active":false}""";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _memberId = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(new Dictionary<string, string>
        {
            ["AppSettings:ExternalAuthUrl"] = "https://login.example/auth",
            ["AppSettings:ExternalAuthSendsPlans"] = "true",
            ["AppSettings:EnableOrganizationMemberManagement"] = "true"
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await _factory.CreateUserAsync(Admin, isAdmin: true);
        var owner = await _factory.CreateUserAsync(Owner);
        _memberId = (await _factory.CreateUserAsync(Member)).Id;
        await _factory.CreateUserAsync(Stranger);
        await SetPlanAsync(Member, NoPlan);

        var visibilities = new Dictionary<Guid, Visibility>();
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            var org = Seed.Organization(context, Org, ownerId: owner.Id);
            org.Users = [new OrganizationUser { UserId = _memberId, Permissions = OrganizationPermissions.ReadWrite }];
            Seed.Dataset(context, org, PrivateDs);
            visibilities[Seed.Dataset(context, org, PublicDs).InternalRef] = Visibility.Public;
            await context.SaveChangesAsync();
        }

        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string ddbPath, string key, string? _) =>
                key == Services.Adapters.SafeMetaManager.VisibilityField &&
                Guid.TryParse(Path.GetFileName(ddbPath.TrimEnd('/', '\\')), out var internalRef) &&
                visibilities.TryGetValue(internalRef, out var visibility)
                    ? $$"""{"data":{{(int)visibility}},"id":"v","mtime":0}"""
                    : throw new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);
        // The dataset entry (GET /orgs/{org}/ds/{ds}) of an empty index
        _factory.DdbWrapper.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
            [
                new Registry.Ports.DroneDB.Entry
                {
                    Path = "file://" + path.Replace('\\', '/'),
                    Type = EntryType.DroneDB,
                    Properties = new Dictionary<string, JsonElement> { ["entries"] = JsonSerializer.SerializeToElement(0) }
                }
            ]);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string url, string? user,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        if (user != null)
            request.AsUser(user, isAdmin: user == Admin);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<(HttpStatusCode Status, string Body)> PutPlanAsync(string user, string plan, string caller = Admin) =>
        await SendAsync(HttpMethod.Put, $"/users/{user}/plan", caller,
            new StringContent($$"""{"plan":{{plan}},"maxStorageMB":1024}""", System.Text.Encoding.UTF8, "application/json"));

    private async Task SetPlanAsync(string user, string plan)
    {
        var (status, body) = await PutPlanAsync(user, plan);
        status.ShouldBe(HttpStatusCode.NoContent, body);
    }

    // The status of each caller for the private and the public dataset of the owner
    private async Task<string> DatasetsAsync(string? user) =>
        $"{(int)(await SendAsync(HttpMethod.Get, PrivateUrl, user)).Status} " +
        $"{(int)(await SendAsync(HttpMethod.Get, PublicUrl, user)).Status}";

    private async Task<bool> ListsAsync(string url, string user, string text)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, url, user);
        status.ShouldBe(HttpStatusCode.OK, body);
        return body.Contains(text, StringComparison.Ordinal);
    }

    private async Task<bool> JobsMayReadAsync(string userId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IUserDatasetAccess>()
            .CanReadAsync(userId, Org, PrivateDs, default);
    }

    // The plan of the owner; then what the member, a stranger, a visitor and the owner get for the private and the
    // public dataset, and whether the member and the owner have the organization in their lists
    [TestCase(Professional, "200 200", "403 200", "401 200", "200 200", true, true, TestName = "A plan with a team")]
    [TestCase(Basic, "403 200", "403 200", "401 200", "200 200", false, true, TestName = "A plan without a team")]
    [TestCase(NoPlan, "403 403", "403 403", "401 401", "403 403", false, false, TestName = "No plan")]
    [TestCase("\"none\"", "", "", "", "", false, false, TestName = "A plan that is not an object is refused")]
    public async Task ThePlanOfTheOwner_DecidesFromTheNextRequest(string plan, string member, string stranger,
        string visitor, string owner, bool memberLists, bool ownerLists)
    {
        // A team first, so that every list has something to lose
        await SetPlanAsync(Owner, Professional);
        (await ListsAsync("/orgs", Member, Org)).ShouldBeTrue();
        (await ListsAsync("/stac/collections", Member, PrivateDs)).ShouldBeTrue();

        if (member.Length == 0)
        {
            (await PutPlanAsync(Owner, plan)).Status.ShouldBe(HttpStatusCode.BadRequest);
            return;
        }

        await SetPlanAsync(Owner, plan);

        (await DatasetsAsync(Member)).ShouldBe(member, "member");
        (await DatasetsAsync(Stranger)).ShouldBe(stranger, "stranger");
        (await DatasetsAsync(null)).ShouldBe(visitor, "visitor");
        (await DatasetsAsync(Owner)).ShouldBe(owner, "owner");
        (await DatasetsAsync(Admin)).ShouldBe("200 200", "administrator");

        (await ListsAsync("/orgs", Member, Org)).ShouldBe(memberLists);
        (await ListsAsync("/users/me", Member, Org)).ShouldBe(memberLists);
        (await ListsAsync("/stac/collections", Member, PrivateDs)).ShouldBe(memberLists);
        (await ListsAsync("/orgs", Owner, Org)).ShouldBe(ownerLists);
        (await ListsAsync("/users/me", Owner, Org)).ShouldBe(ownerLists);
        (await JobsMayReadAsync(_memberId)).ShouldBe(memberLists, "the digest of a job");

        var share = await SendAsync(HttpMethod.Post, "/share/init", Member,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["tag"] = $"{Org}/{PrivateDs}" }));
        share.Status.ShouldBe(memberLists ? HttpStatusCode.OK : HttpStatusCode.Forbidden, share.Body);
    }

    [Test]
    public async Task AChangeOfTheMembers_IsSeenByTheNextList()
    {
        await SetPlanAsync(Owner, Professional);
        (await ListsAsync("/stac/collections", Stranger, PrivateDs)).ShouldBeFalse();

        var add = await SendAsync(HttpMethod.Post, $"/users/{Stranger}/orgs", Admin,
            new StringContent($$"""{"orgSlug":"{{Org}}","permissions":0}""", System.Text.Encoding.UTF8, "application/json"));
        add.Status.ShouldBe(HttpStatusCode.OK, add.Body);
        (await ListsAsync("/stac/collections", Stranger, PrivateDs)).ShouldBeTrue();

        var remove = await SendAsync(HttpMethod.Delete, $"/users/{Stranger}/orgs/{Org}", Admin);
        remove.Status.ShouldBe(HttpStatusCode.OK, remove.Body);
        (await ListsAsync("/stac/collections", Stranger, PrivateDs)).ShouldBeFalse();
    }

    [Test]
    public async Task AGuest_CreatesNothingOfTheirOwn_AndTheHubIsToldSo()
    {
        await SetPlanAsync(Owner, Professional);

        var me = JsonNode.Parse((await SendAsync(HttpMethod.Get, "/users/me", Member)).Body)!;
        me["account"]!.ToJsonString().ShouldBe(
            """{"service":false,"team":false,"branding":false,"guest":true,"ownsOrganizations":false}""");

        var organization = await SendAsync(HttpMethod.Post, "/orgs", Member, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["slug"] = "plan-guest-org", ["name"] = "plan-guest-org" }));
        organization.Status.ShouldBe(HttpStatusCode.Forbidden, organization.Body);

        // A share with no organization would make the own one
        var share = await SendAsync(HttpMethod.Post, "/share/init", Member,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["datasetName"] = "mine" }));
        share.Status.ShouldBe(HttpStatusCode.Forbidden, share.Body);
    }

    // The batch was opened with the right to write, and the dataset stays readable to everybody
    [Test]
    public async Task ARunningShareUpload_EndsWithTheRightToWrite()
    {
        await SetPlanAsync(Owner, Professional);
        var init = await SendAsync(HttpMethod.Post, "/share/init", Member,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["tag"] = $"{Org}/{PublicDs}" }));
        init.Status.ShouldBe(HttpStatusCode.OK, init.Body);
        var batch = JsonNode.Parse(init.Body)!["token"]!.GetValue<string>();
        (await SendAsync(HttpMethod.Get, $"/share/info/{batch}", Member)).Status.ShouldBe(HttpStatusCode.OK);

        await SetPlanAsync(Owner, Basic);

        var commit = await SendAsync(HttpMethod.Post, $"/share/commit/{batch}", Member);
        commit.Status.ShouldBe(HttpStatusCode.Forbidden, commit.Body);
    }

    // Another host changes the plan: nothing tells this one, which still holds what it read about the owner before
    [Test]
    public async Task ANewStacListing_IsMadeFromThePlanAsStored()
    {
        await SetPlanAsync(Owner, Professional);
        (await ListsAsync("/stac/collections", Member, PrivateDs)).ShouldBeTrue();

        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var owner = await identity.Users.SingleAsync(u => u.UserName == Owner);
            owner.Metadata = new Dictionary<string, object>
            {
                ["plan"] = JsonSerializer.Deserialize<JsonElement>(Basic)
            };
            await identity.SaveChangesAsync();
        }

        (await ListsAsync("/stac/collections?limit=7", Member, PrivateDs)).ShouldBeFalse();
    }

    // A guest keeps a session only while a team has them
    [TestCase(Professional, HttpStatusCode.OK)]
    [TestCase(Basic, HttpStatusCode.Unauthorized)]
    public async Task TheSessionOfAGuest_IsRenewedWhileInATeam(string plan, HttpStatusCode status)
    {
        await SetPlanAsync(Owner, plan);

        var refresh = await SendAsync(HttpMethod.Post, "/users/authenticate/refresh", Member);

        refresh.Status.ShouldBe(status, refresh.Body);
    }

    [Test]
    public async Task TheRouteOfThePlan_IsForAdministrators()
    {
        (await PutPlanAsync(Owner, Professional, caller: Stranger)).Status.ShouldBe(HttpStatusCode.Forbidden);

        var unknown = await PutPlanAsync("plan-nobody", Professional);
        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        unknown.Body.ShouldContain("does not exist");
    }

    [TestCase(false, TestName = "Delete of a user of a sign-in service deactivates")]
    [TestCase(true, TestName = "Delete with the account removes the user")]
    public async Task DeleteUser(bool removeAccount)
    {
        var name = $"plan-leaving-{removeAccount}".ToLowerInvariant();
        await _factory.CreateUserAsync(name);
        var form = new Dictionary<string, string> { ["userName"] = name };
        if (removeAccount)
            form["removeAccount"] = "true";

        var (status, body) = await SendAsync(HttpMethod.Delete, "/users", Admin, new FormUrlEncodedContent(form));

        status.ShouldBe(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!["accountRemoved"]!.GetValue<bool>().ShouldBe(removeAccount);
        var stillThere = await SendAsync(HttpMethod.Get, $"/users/{name}/meta", Admin);
        stillThere.Status.ShouldBe(removeAccount ? HttpStatusCode.BadRequest : HttpStatusCode.OK, stillThere.Body);
    }
}
