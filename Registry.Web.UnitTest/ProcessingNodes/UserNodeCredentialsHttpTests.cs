using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The personal tokens of a user for the shared-token nodes of the configuration, through HTTP on the real host: the list in
/// configured order, a save that asks the node first and stores the state it found (and nothing when the URL is no node), a
/// test of the stored token, the removal, that a user reaches only their own rows, that the id is stored as the configuration
/// spells it, the probe limit, what is never returned or logged, and the switch of the nodes users add. Also what the
/// operator's own routes and the organization routes say about a shared-token node.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserNodeCredentialsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UserNodeCredentialsHttpTests
{
    private const string P = "AppSettings:ProcessingPlatform:";
    private const string Token = "tkn-personal-9f1c-secret";
    private const string LightningHost = "lightning.example";
    private const string SecondHost = "second.example";
    private const string Credentials = "/users/processingNodeCredentials";

    private NodeWorld _world = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _world = await StartAsync(Settings());

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    // A server-token node (cfg) from the harness, then two shared-token nodes: one linked to the preset, one not
    internal static Dictionary<string, string> Settings(params (string Key, string Value)[] more)
    {
        var map = new Dictionary<string, string>
        {
            [P + "NodeOdx:1:Id"] = "Lightning",
            [P + "NodeOdx:1:Url"] = $"https://{LightningHost}",
            [P + "NodeOdx:1:Title"] = "WebODM Lightning",
            [P + "NodeOdx:1:RequiresUserToken"] = "true",
            [P + "NodeOdx:1:PresetId"] = "webodm-lightning",
            [P + "NodeOdx:2:Id"] = "second",
            [P + "NodeOdx:2:Url"] = $"https://{SecondHost}",
            [P + "NodeOdx:2:Title"] = "Second",
            [P + "NodeOdx:2:RequiresUserToken"] = "true"
        };
        foreach (var (key, value) in more)
            map[P + key] = value;
        return map;
    }

    [SetUp]
    public async Task SetUp()
    {
        // Each test starts with nodes that answer, no token stored, and a clock past every probe limit
        _world.Answer(LightningHost, _ => Verified);
        _world.Answer(SecondHost, _ => Verified);
        using var scope = _world.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        await db.UserNodeCredentials.ExecuteDeleteAsync();
        _world.Time.Advance(TimeSpan.FromSeconds(60));
    }

    private async Task<Reply> PutToken(string? user, string nodeId, string json)
    {
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        return await _world.SendAsync(HttpMethod.Put, $"{Credentials}/{nodeId}", user, json);
    }

    private Task<Reply> Save(string? user, string nodeId, string token = Token) =>
        PutToken(user, nodeId, $$"""{"token":"{{token}}"}""");

    private async Task<Reply> TestToken(string? user, string nodeId)
    {
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        return await _world.SendAsync(HttpMethod.Post, $"{Credentials}/{nodeId}/test", user);
    }

    private async Task<List<UserNodeCredential>> RowsAsync(string? userId = null)
    {
        using var scope = _world.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        return await db.UserNodeCredentials.AsNoTracking().Where(c => userId == null || c.UserId == userId).ToListAsync();
    }

    // ---- The list ----

    [Test]
    public async Task TheList_HasOneRowForEachSharedNode_InConfiguredOrder_WithoutTheServerTokenNode_AndTheHelpLinkOfThePreset()
    {
        var reply = await _world.GetAsync(Credentials, Writer);

        reply.Status.ShouldBe(200, reply.Text);
        var rows = reply.Json.AsArray();
        rows.Select(r => r!["configNodeId"]!.GetValue<string>()).ShouldBe(["Lightning", "second"]);
        rows[0]!["title"]!.GetValue<string>().ShouldBe("WebODM Lightning");
        rows[0]!["hasToken"]!.GetValue<bool>().ShouldBeFalse();
        rows[0]!["verified"]!.GetValue<bool>().ShouldBeFalse();
        rows[0]!["lastVerifyError"].ShouldBeNull();
        rows[0]!["tokenHelpUrl"]!.GetValue<string>().ShouldBe("https://webodm.net/register?utm_source=dronedb-hub&utm_medium=referral&utm_campaign=webodm-lightning");
        rows[1]!["title"]!.GetValue<string>().ShouldBe("Second");
        rows[1]!["tokenHelpUrl"].ShouldBeNull();
        reply.Text.ShouldNotContain("https://lightning.example");
        reply.Text.ShouldNotContain("cfg");
    }

    [Test]
    public async Task AnAnonymousCaller_IsNotSignedIn_OnEveryRoute()
    {
        (await _world.GetAsync(Credentials, null)).Status.ShouldBe(401);
        (await _world.SendAsync(HttpMethod.Put, $"{Credentials}/Lightning", null, $$"""{"token":"{{Token}}"}""")).Status.ShouldBe(401);
        (await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/Lightning", null, "{}")).Status.ShouldBe(401);
        (await _world.SendAsync(HttpMethod.Post, $"{Credentials}/Lightning/test", null)).Status.ShouldBe(401);
        (await _world.GetAsync("/sys/processingNodes/presets", null)).Status.ShouldBe(401);
    }

    // ---- Save ----

    [Test]
    public async Task ASave_AsksTheNodeWithTheToken_StoresItEncrypted_UnderTheIdAsTheConfigurationSpellsIt_AndNeverReturnsIt()
    {
        var reply = await Save(Writer, "LIGHTNING");

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["configNodeId"]!.GetValue<string>().ShouldBe("Lightning");
        reply.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["lastVerifyError"].ShouldBeNull();
        reply.Text.ShouldNotContain(Token);

        var row = (await RowsAsync(_world.IdOf(Writer))).ShouldHaveSingleItem();
        row.ConfigNodeId.ShouldBe("Lightning");
        row.ProtectedToken.ShouldNotContain(Token);
        row.Version.ShouldBe(1);
        row.VerifiedAtUtc.ShouldNotBeNull();
        _world.LastProbe.Url.ShouldBe($"https://{LightningHost}");
        _world.LastProbe.Token.ShouldBe(Token);
        _world.LastProbe.Guarded.ShouldBeTrue();

        // The list now says there is a token, without saying which
        var list = await _world.GetAsync(Credentials, Writer);
        list.Json[0]!["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        list.Text.ShouldNotContain(Token);
        list.Text.ShouldNotContain(row.ProtectedToken);
    }

    [Test]
    public async Task ASecondSave_ReplacesTheToken_AndAddsOneToTheVersion()
    {
        await Save(Writer, "Lightning", "first-token");
        var second = await Save(Writer, "Lightning", "second-token");

        second.Status.ShouldBe(200, second.Text);
        var row = (await RowsAsync(_world.IdOf(Writer))).ShouldHaveSingleItem();
        row.Version.ShouldBe(2);
        _world.LastProbe.Token.ShouldBe("second-token");
    }

    [Test]
    public async Task ATokenTheNodeRejects_IsStoredWithTheTokenSentence_AndAnUnreachableNodeWithItsReason()
    {
        _world.Answer(LightningHost, _ => Raw(401));
        var rejected = await Save(Writer, "Lightning");
        _world.Answer(SecondHost, _ => Raw(503));
        var unreachable = await Save(Writer, "second");

        rejected.Status.ShouldBe(200, rejected.Text);
        rejected.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        rejected.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.TokenRejected);
        rejected.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        unreachable.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node could not be reached: server error 503.");
        (await RowsAsync(_world.IdOf(Writer))).Count.ShouldBe(2);
    }

    [Test]
    public async Task AUrlThatIsNoNode_StoresNothing_AndNothingOfAnOlderTokenChanges()
    {
        await Save(Writer, "Lightning", "good-token");
        _world.Answer(LightningHost, _ => new NodeOdxRawResponse(200, "<html>hello</html>"));

        var reply = await Save(Writer, "Lightning", "other-token");

        reply.Status.ShouldBe(400);
        reply.Error("token").ShouldBe(NodeSentences.NotNode);
        var row = (await RowsAsync(_world.IdOf(Writer))).ShouldHaveSingleItem();
        row.Version.ShouldBe(1);
        row.VerifiedAtUtc.ShouldNotBeNull();
    }

    [Test]
    public async Task ARedirectToAnotherHost_AndAnAddressTheHubDoesNotAllow_StoreNothing_WithTheirOwnSentences()
    {
        _world.Fail(LightningHost, new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect));
        _world.Fail(SecondHost, new NodeOdxRefusedException(NodeOdxRefusal.PrivateNetwork));

        var redirect = await Save(Writer, "Lightning");
        var privateAddress = await Save(Writer, "second");

        redirect.Status.ShouldBe(400);
        redirect.Error("token").ShouldBe(NodeSentences.Redirect);
        privateAddress.Status.ShouldBe(400);
        privateAddress.Error("token").ShouldBe(NodeSentences.PrivateNetwork);
        (await RowsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task ASave_ForAServerTokenNode_Is400_ForAnUnknownNode404_AndWithoutATokenOrABody400()
    {
        var probesBefore = _world.Probed.Count;
        var serverToken = await Save(Writer, "cfg");
        var unknown = await Save(Writer, "nope");
        var blank = await PutToken(Writer, "Lightning", """{"token":"  "}""");
        var missing = await PutToken(Writer, "Lightning", "{}");

        serverToken.Status.ShouldBe(400);
        serverToken.Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.NoPersonalToken);
        unknown.Status.ShouldBe(404);
        unknown.Json["detail"]!.GetValue<string>().ShouldBe("NodeODX node 'nope' is not configured.");
        blank.Status.ShouldBe(400);
        blank.Error("token").ShouldBe("Enter your token.");
        missing.Status.ShouldBe(400);
        (await RowsAsync()).ShouldBeEmpty();
        _world.Probed.Count.ShouldBe(probesBefore);
    }

    [Test]
    public async Task ASecondProbeOfTheSameHostInTheInterval_Is429WithTheWait_AndStoresNothing_WhileAnotherUserIsNotLimited()
    {
        var first = await Save(Writer, "Lightning", "one");
        var second = await _world.SendAsync(HttpMethod.Put, $"{Credentials}/Lightning", Writer, """{"token":"two"}""");
        var other = await _world.SendAsync(HttpMethod.Put, $"{Credentials}/Lightning", OrgAdmin, """{"token":"three"}""");

        first.Status.ShouldBe(200);
        second.Status.ShouldBe(429);
        int.Parse(second.Header("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture).ShouldBeInRange(1, 10);
        other.Status.ShouldBe(200, "a permit is per user");
        (await RowsAsync(_world.IdOf(Writer))).Single().Version.ShouldBe(1);
    }

    // ---- Test ----

    [Test]
    public async Task ATest_ProbesWithTheStoredToken_AndWritesTheStateItFound_WithoutChangingTheVersion()
    {
        await Save(Writer, "Lightning");
        _world.Answer(LightningHost, _ => Raw(401));

        var rejected = await TestToken(Writer, "Lightning");

        rejected.Status.ShouldBe(200, rejected.Text);
        rejected.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        rejected.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.TokenRejected);
        var row = (await RowsAsync(_world.IdOf(Writer))).Single();
        row.VerifyError.ShouldBe(NodeSentences.TokenRejected);
        row.VerifiedAtUtc.ShouldBeNull();
        row.Version.ShouldBe(1);
        _world.LastProbe.Token.ShouldBe(Token);

        _world.Answer(LightningHost, _ => Verified);
        var fixedAgain = await TestToken(Writer, "lightning");
        fixedAgain.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        (await RowsAsync(_world.IdOf(Writer))).Single().VerifiedAtUtc.ShouldNotBeNull();
    }

    [Test]
    public async Task ATestThatFindsNoNode_IsToldToTheCaller_AndWritesNothing()
    {
        await Save(Writer, "Lightning");
        _world.Answer(LightningHost, _ => new NodeOdxRawResponse(404, ""));

        var reply = await TestToken(Writer, "Lightning");

        reply.Status.ShouldBe(200);
        reply.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        reply.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.NotNode);
        (await RowsAsync(_world.IdOf(Writer))).Single().VerifiedAtUtc.ShouldNotBeNull("the stored state is kept");
    }

    [Test]
    public async Task ATest_WithoutAStoredToken_Is404_AndCreatesNoRow_ForAnUnknownNodeToo()
    {
        var probesBefore = _world.Probed.Count;
        var none = await TestToken(Writer, "Lightning");
        var serverToken = await TestToken(Writer, "cfg");
        var unknown = await TestToken(Writer, "nope");

        none.Status.ShouldBe(404);
        serverToken.Status.ShouldBe(404);
        unknown.Status.ShouldBe(404);
        (await RowsAsync()).ShouldBeEmpty();
        _world.Probed.Count.ShouldBe(probesBefore);
    }

    // ---- Delete ----

    [Test]
    public async Task ADelete_RemovesTheCallersToken_AcceptsAnEmptyObject_AndIs204AlsoWithoutOne()
    {
        await Save(Writer, "Lightning");

        var removed = await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/Lightning", Writer, "{}");
        var again = await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/lightning", Writer);
        var never = await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/second", Writer, "{}");
        var serverToken = await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/cfg", Writer, "{}");
        var unknown = await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/nope", Writer, "{}");

        removed.Status.ShouldBe(204);
        again.Status.ShouldBe(204);
        never.Status.ShouldBe(204);
        serverToken.Status.ShouldBe(204);
        unknown.Status.ShouldBe(404);
        (await RowsAsync()).ShouldBeEmpty();
    }

    // ---- Whose token ----

    [Test]
    public async Task AUser_ReachesOnlyTheirOwnTokens_NobodyElsesNotEvenAnAdministrator()
    {
        await Save(Writer, "Lightning", "token-of-a");

        foreach (var user in new[] { OrgAdmin, InstanceAdmin })
        {
            var list = await _world.GetAsync(Credentials, user);
            list.Json[0]!["hasToken"]!.GetValue<bool>().ShouldBeFalse(user);
            list.Text.ShouldNotContain("token-of-a");

            var test = await TestToken(user, "Lightning");
            test.Status.ShouldBe(404, user);
            (await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/Lightning", user, "{}")).Status.ShouldBe(204);
        }

        // Nothing was created for them, and the token of A is still there, as A left it
        var rows = await RowsAsync();
        rows.ShouldHaveSingleItem().UserId.ShouldBe(_world.IdOf(Writer));
        (await _world.GetAsync(Credentials, Writer)).Json[0]!["hasToken"]!.GetValue<bool>().ShouldBeTrue();

        // A save by B is B's own row: A's is untouched
        (await Save(OrgAdmin, "Lightning", "token-of-b")).Status.ShouldBe(200);
        (await RowsAsync()).Count.ShouldBe(2);
        (await RowsAsync(_world.IdOf(Writer))).Single().Version.ShouldBe(1);
    }

    [Test]
    public async Task NothingOfAToken_IsLogged_AndEveryOutcomeIsLoggedAtInformationWithTheNodeAndTheHost()
    {
        _world.Logs.Clear();

        await Save(Writer, "Lightning");
        await TestToken(Writer, "Lightning");
        await _world.SendAsync(HttpMethod.Delete, $"{Credentials}/Lightning", Writer, "{}");

        string[] messages = [.. _world.Logs.Records.Select(r => r.Message)];
        messages.ShouldContain(m => m.StartsWith("Personal token stored") && m.Contains("Lightning") && m.Contains(LightningHost));
        messages.ShouldContain(m => m.StartsWith("Personal token for shared processing node") && m.Contains("tested"));
        messages.ShouldContain(m => m.StartsWith("Personal token removed"));
        messages.ShouldContain(m => m.StartsWith("Probe of shared processing node") && m.Contains("Verified"));
        foreach (var record in _world.Logs.Records)
        {
            record.Message.ShouldNotContain(Token);
            record.Message.ShouldNotContain("token=", Case.Insensitive);
            record.Message.ShouldNotContain($"https://{LightningHost}");
        }
    }

    // ---- What the operator's routes and the organization routes say of a shared-token node ----

    [Test]
    public async Task TheOperatorsRoutes_ListAndServeTheServerTokenNodesOnly_AsTheyDidBeforeTheSharedNodeWasConfigured()
    {
        var list = await _world.GetAsync("/sys/processingNodes", Writer);
        var options = await _world.GetAsync("/sys/processingNodes/Lightning/options", Writer);
        var status = await _world.GetAsync("/sys/processingNodes/Lightning/status", Writer);

        list.Status.ShouldBe(200);
        list.Json.AsArray().Select(n => n!["id"]!.GetValue<string>()).ShouldBe(["cfg"]);
        options.Status.ShouldBe(404);
        status.Status.ShouldBe(404);
        options.Text.ShouldNotContain(LightningHost);
    }

    [Test]
    public async Task TheOptionsAndTheStatusOfASharedNode_AreReadThroughTheOrganizationWithTheCallersOwnToken()
    {
        var org = await _world.NewOrganizationAsync();
        var asked = new List<NodeOdxEndpoint>();
        _world.Node.Setup(n => n.GetOptionsAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, CancellationToken>((endpoint, _) =>
            {
                asked.Add(endpoint);
                return Task.FromResult<IReadOnlyList<NodeOdxOption>>([new NodeOdxOption("dem-resolution", "float", "cm/pixel", "Resolution (default: %(default)s)", 5)]);
            });
        _world.Node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, CancellationToken>((endpoint, _) =>
            {
                asked.Add(endpoint);
                return Task.FromResult(new NodeOdxInfo("1.5.3", 0, 1, "lgt", null));
            });

        // Without a token of their own the node needs one, whatever the other users stored
        await Save(OrgAdmin, "Lightning", "token-of-the-admin");
        var noToken = await _world.GetAsync(Route(org, "Lightning/options"), Writer);
        var noTokenStatus = await _world.GetAsync(Route(org, "lightning/status"), Writer);
        await Save(Writer, "Lightning", Token);
        var options = await _world.GetAsync(Route(org, "Lightning/options"), Writer);
        var status = await _world.GetAsync(Route(org, "lightning/status"), Writer);

        noToken.Status.ShouldBe(400);
        noToken.Json["detail"]!.GetValue<string>().ShouldBe("Add your token for WebODM Lightning to use this node.");
        noTokenStatus.Status.ShouldBe(400);
        options.Status.ShouldBe(200, options.Text);
        options.Json[0]!["name"]!.GetValue<string>().ShouldBe("dem-resolution");
        status.Status.ShouldBe(200, status.Text);
        status.Json["id"]!.GetValue<string>().ShouldBe("Lightning");
        status.Json["engine"]!.GetValue<string>().ShouldBe("lgt");
        asked.ShouldAllBe(e => e.Token == Token && e.Guarded && e.Url == $"https://{LightningHost}");
        asked.Count.ShouldBe(2);
        options.Text.ShouldNotContain(Token);
        status.Text.ShouldNotContain(Token);
    }

    [Test]
    public async Task TheTestOfAnOrganizationNode_ServesOrganizationNodesOnly_ASharedNodeIsTestedWithItsCredentialRoute()
    {
        var org = await _world.NewOrganizationAsync();
        await Save(Writer, "Lightning");

        var test = await _world.SendAsync(HttpMethod.Post, Route(org, "Lightning/test"), Writer);

        test.Status.ShouldBe(404);
        test.Json["detail"]!.GetValue<string>().ShouldBe("NodeODX node 'Lightning' is not configured.");
    }

    [Test]
    public async Task ASharedNodeIsServedByTheOrganizationRoutes_OnlyWhereTheNodesUsersAddAreOn()
    {
        using var world = await StartAsync(Settings(("AllowedOrgs:0", "nw-org-2")));
        world.Answer(LightningHost, _ => Verified);
        var outside = await world.NewOrganizationAsync();
        var inside = await world.NewOrganizationAsync();
        world.Time.Advance(TimeSpan.FromSeconds(11));
        (await world.SendAsync(HttpMethod.Put, $"{Credentials}/Lightning", Writer, $$"""{"token":"{{Token}}"}""")).Status.ShouldBe(200);

        (await world.GetAsync(Route(outside, "Lightning/options"), Writer)).Status.ShouldBe(403);
        world.Node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NodeOdxInfo("1.5.3", 0, 1, "lgt", null));
        (await world.GetAsync(Route(inside, "Lightning/status"), Writer)).Status.ShouldBe(200);
    }

    // ---- The switch ----

    // Routes 8 to 12 have no organization: the switch and the roles decide
    private static IEnumerable<(string Name, HttpMethod Method, string Url, string? Body)> Routes() =>
    [
        ("list", HttpMethod.Get, Credentials, null),
        ("save", HttpMethod.Put, $"{Credentials}/Lightning", $$"""{"token":"{{Token}}"}"""),
        ("remove", HttpMethod.Delete, $"{Credentials}/Lightning", "{}"),
        ("test", HttpMethod.Post, $"{Credentials}/Lightning/test", null),
        ("presets", HttpMethod.Get, "/sys/processingNodes/presets", null)
    ];

    [Test]
    public async Task WithTheSwitchOff_EveryRoute_IsForbidden_EvenForAnAdministrator_AndNothingIsProbed()
    {
        using var world = await StartAsync(Settings(("AllowUserNodes", "false")));

        foreach (var user in new[] { Writer, Owner, InstanceAdmin })
            foreach (var (name, method, url, body) in Routes())
                (await world.SendAsync(method, url, user, body)).Status.ShouldBe(403, $"{user} {name}");

        world.Probed.ShouldBeEmpty();
        // The server-token node of the operator is not touched by the switch
        (await world.GetAsync("/sys/processingNodes", Writer)).Json[0]!["id"]!.GetValue<string>().ShouldBe("cfg");
    }

    [Test]
    public async Task ARoleList_ServesOnlyTheRolesItNames_OnTheRoutesWithoutAnOrganization()
    {
        using var world = await StartAsync(Settings(("AllowedRoles:0", "admin")));
        world.Answer(LightningHost, _ => Verified);

        foreach (var (name, method, url, body) in Routes())
            (await world.SendAsync(method, url, Writer, body)).Status.ShouldBe(403, name);

        world.Time.Advance(TimeSpan.FromSeconds(11));
        (await world.GetAsync(Credentials, InstanceAdmin)).Status.ShouldBe(200);
        (await world.SendAsync(HttpMethod.Put, $"{Credentials}/Lightning", InstanceAdmin, $$"""{"token":"{{Token}}"}""")).Status.ShouldBe(200);
    }

    [Test]
    public async Task TheOrganizationList_DoesNotNarrowTheRoutesWithoutAnOrganization()
    {
        using var world = await StartAsync(Settings(("AllowedOrgs:0", "some-other-org")));

        (await world.GetAsync(Credentials, Writer)).Status.ShouldBe(200);
        (await world.GetAsync("/sys/processingNodes/presets", Writer)).Status.ShouldBe(200);
    }
}
