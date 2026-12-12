using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The switch of the nodes users add and its lists, as the server enforces them whatever the client shows: with the feature
/// off for the instance, for the user's role or for the organization every route of the nodes answers 403 (the features feed
/// says whether the instance and the role allow it), the rules of a URL that a setting changes after a row was saved, and
/// the keys that open http and the host list.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserNodeGateHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UserNodeGateHttpTests
{
    private const string P = "AppSettings:ProcessingPlatform:";

    private static async Task<NodeWorld> World(params (string Key, string Value)[] settings)
    {
        var map = new Dictionary<string, string>();
        foreach (var (key, value) in settings)
            map[P + key] = value;
        return await StartAsync(map);
    }

    // Every route of the nodes, as one call each: the list, add, change, remove, test, options and status
    private static IEnumerable<(string Name, HttpMethod Method, string Url, string? Body)> Routes(string org) =>
    [
        ("list", HttpMethod.Get, Route(org), null),
        ("add", HttpMethod.Post, Route(org), """{"title":"X","url":"https://gate.example"}"""),
        ("change", HttpMethod.Put, Route(org, "o_aaaaaaaaaaaaaaaa"), """{"version":1}"""),
        ("remove", HttpMethod.Delete, Route(org, "o_aaaaaaaaaaaaaaaa"), "{}"),
        ("test", HttpMethod.Post, Route(org, "o_aaaaaaaaaaaaaaaa/test"), null),
        ("options", HttpMethod.Get, Route(org, "o_aaaaaaaaaaaaaaaa/options"), null),
        ("status", HttpMethod.Get, Route(org, "o_aaaaaaaaaaaaaaaa/status"), null)
    ];

    private static async Task<bool?> UserNodesEnabledAsync(NodeWorld world, string? user)
    {
        var features = await world.GetAsync("/sys/features", user);
        features.Status.ShouldBe(200);
        return features.Json["userNodesEnabled"]?.GetValue<bool>();
    }

    [Test]
    public async Task ByDefault_TheFeedSaysTheFeatureIsOn_ForAnyone()
    {
        using var world = await World();

        (await UserNodesEnabledAsync(world, null)).ShouldBe(true);
        (await UserNodesEnabledAsync(world, Writer)).ShouldBe(true);
    }

    [Test]
    public async Task WithTheSwitchOff_EveryRoute_AnswersForbidden_AndTheFeedSaysOff_AndAConfiguredNodeIsStillServed()
    {
        using var world = await World(("AllowUserNodes", "false"));
        var org = await world.NewOrganizationAsync();

        foreach (var user in new[] { OrgAdmin, Owner, InstanceAdmin })
            foreach (var (name, method, url, body) in Routes(org))
            {
                var reply = await world.SendAsync(method, url, user, body);
                reply.Status.ShouldBe(403, $"{user} {name}: {reply.Text}");
            }

        // The gate comes first: not even the existence of the organization is told
        (await world.GetAsync(Route("no-such-org"), Writer)).Status.ShouldBe(403);
        (await UserNodesEnabledAsync(world, Writer)).ShouldBe(false);
        (await UserNodesEnabledAsync(world, null)).ShouldBe(false);

        // What the operator configured is not touched by the switch
        (await world.GetAsync("/sys/processingNodes", Writer)).Json[0]!["id"]!.GetValue<string>().ShouldBe("cfg");
        world.Probed.ShouldBeEmpty();
    }

    [Test]
    public async Task AnOrganizationOutsideTheList_IsRefusedEveryRoute_WhileTheOneInItIsServed_AndTheFeedStaysOn()
    {
        using var world = await World(("AllowedOrgs:0", "nw-org-2"));
        var outside = await world.NewOrganizationAsync();
        var inside = await world.NewOrganizationAsync();
        inside.ShouldBe("nw-org-2");

        foreach (var (name, method, url, body) in Routes(outside))
            (await world.SendAsync(method, url, OrgAdmin, body)).Status.ShouldBe(403, name);

        (await world.GetAsync(Route(inside), Writer)).Status.ShouldBe(200);
        (await world.CreateAsync(inside, "Ok", world.NewHost())).Status.ShouldBe(201);
        (await UserNodesEnabledAsync(world, Writer)).ShouldBe(true);
    }

    [Test]
    public async Task ARoleList_ServesOnlyTheRolesItNames_AndTheFeedSaysItPerCaller()
    {
        using var world = await World(("AllowedRoles:0", "admin"));
        var org = await world.NewOrganizationAsync();

        foreach (var (name, method, url, body) in Routes(org))
            (await world.SendAsync(method, url, OrgAdmin, body)).Status.ShouldBe(403, name);

        (await world.GetAsync(Route(org), InstanceAdmin)).Status.ShouldBe(200);
        (await UserNodesEnabledAsync(world, OrgAdmin)).ShouldBe(false);
        (await UserNodesEnabledAsync(world, null)).ShouldBe(false);
        (await UserNodesEnabledAsync(world, InstanceAdmin)).ShouldBe(true);
    }

    // ---- http and the list of hosts ----

    [Test]
    public async Task WithTheKeyOn_AnHttpNodeIsSaved_AndTheRowSaysItsTokenTravelsUnencrypted()
    {
        using var world = await World(("AllowInsecureNodeUrls", "true"));
        var org = await world.NewOrganizationAsync();

        var created = await world.CreateAsync(org, "Lan box", "10.0.0.7:3000", Token, scheme: "http");

        created.Status.ShouldBe(201, created.Text);
        created.Json["insecure"]!.GetValue<bool>().ShouldBeTrue();
        created.Json["displayHost"]!.GetValue<string>().ShouldBe("10.0.0.7:3000");
        (await world.GetAsync(Route(org), Writer)).Json[0]!["insecure"]!.GetValue<bool>().ShouldBeTrue();
        world.LastProbe.Url.ShouldBe("http://10.0.0.7:3000");
    }

    private const string Token = "tkn-gate-secret";

    [Test]
    public async Task AHostOffTheList_IsRefusedAtSave_WithTheHostSentence_AndTheHostOnItIsSaved()
    {
        using var world = await World(("NodeAllowedHosts:0", "spark1.webodm.net"));
        var org = await world.NewOrganizationAsync();

        var refused = await world.CreateAsync(org, "Elsewhere", world.NewHost());
        var allowed = await world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin,
            """{"title":"Lightning","url":"https://SPARK1.webodm.net"}""");

        refused.Status.ShouldBe(400);
        refused.Error("url").ShouldBe("This host is not allowed on this Hub.");
        allowed.Status.ShouldBe(201, allowed.Text);
        (await world.RowsAsync(org)).Count.ShouldBe(1);
    }

    [Test]
    public async Task ARowSavedBeforeTheHostListWasSet_IsRefusedByTestOptionsAndStatus_WithoutDialingIt_AndAChangeOfItsTitleStillWorks()
    {
        using var world = await World(("NodeAllowedHosts:0", "spark1.webodm.net"));
        var org = await world.NewOrganizationAsync();
        var id = await world.SeedNodeAsync(org, "Older", "https://older.example", version: 1);

        var test = await world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);
        var options = await world.GetAsync(Route(org, id + "/options"), Writer);
        var status = await world.GetAsync(Route(org, id + "/status"), Writer);
        var rename = await world.SendAsync(HttpMethod.Put, Route(org, id), OrgAdmin, """{"version":1,"title":"Older (renamed)"}""");
        var move = await world.SendAsync(HttpMethod.Put, Route(org, id), OrgAdmin, """{"version":2,"url":"https://other.example"}""");

        foreach (var reply in new[] { test, options, status })
        {
            reply.Status.ShouldBe(400);
            reply.Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.HostBlocked);
        }

        rename.Status.ShouldBe(200, "the title of a node is not a change of its address");
        move.Status.ShouldBe(400);
        move.Error("url").ShouldBe(NodeSentences.HostBlocked);
        world.Probed.ShouldBeEmpty();
        world.Node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ATokenChangeOfARowTheListNoLongerAllows_IsRefused_AndDialsNothing()
    {
        using var world = await World(("NodeAllowedHosts:0", "spark1.webodm.net"));
        var org = await world.NewOrganizationAsync();
        var id = await world.SeedNodeAsync(org, "Older", "https://older.example");

        var reply = await world.SendAsync(HttpMethod.Put, Route(org, id), OrgAdmin, """{"version":1,"token":"fresh"}""");

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe(NodeSentences.HostBlocked);
        world.Probed.ShouldBeEmpty();
    }
}
