using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Web.Data.Models;
using Registry.Web.Middlewares;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The routes of the processing nodes of an organization through HTTP on the real host, with a node client that answers what
/// a test says: who may list, add, change, remove and test a node, what is stored and what is never returned, the probe of a
/// new or changed URL or token and the states it stores, the version a change names, the title that is told once, the limit,
/// the rate limit of the probes, and that an id of another organization is an id that does not exist.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~OrganizationProcessingNodesHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class OrganizationProcessingNodesHttpTests
{
    private const string Token = "tkn-9f1c6b7e-secret";
    private const string SecretUrl = "https://secret-host.example/private/path";

    private NodeWorld _world = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _world = await StartAsync(new Dictionary<string, string>
    {
        ["AppSettings:ProcessingPlatform:MaxNodesPerOrganization"] = "4"
    });

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    private static string NotConfigured(string id) => $"NodeODX node '{id}' is not configured.";

    private Task<Reply> Put(string org, string id, string json, string? user = OrgAdmin) =>
        _world.SendAsync(HttpMethod.Put, Route(org, id), user, json);

    // ---- List ----

    [Test]
    public async Task AWriteMember_ListsTheNodes_OldestFirst_WithTheFieldsOfARow_AndNeverTheUrlTheTokenOrItsCiphertext()
    {
        var org = await _world.NewOrganizationAsync();
        var first = (await _world.CreateAsync(org, "Studio box", "secret-host.example", Token)).Json["nodeId"]!.GetValue<string>();
        await _world.SendAsync(HttpMethod.Put, Route(org, first), OrgAdmin, null);
        var second = (await _world.CreateAsync(org, "Second", _world.NewHost())).Json["nodeId"]!.GetValue<string>();
        var stored = (await _world.RowAsync(org, first))!;

        foreach (var user in new[] { Writer, OrgAdmin, Owner, InstanceAdmin })
        {
            var list = await _world.GetAsync(Route(org), user);

            list.Status.ShouldBe(200, $"{user}: {list.Text}");
            var rows = list.Json.AsArray();
            rows.Select(r => r!["nodeId"]!.GetValue<string>()).ShouldBe([first, second]);
            var row = rows[0]!;
            row["title"]!.GetValue<string>().ShouldBe("Studio box");
            row["displayHost"]!.GetValue<string>().ShouldBe("secret-host.example");
            row["verified"]!.GetValue<bool>().ShouldBeTrue();
            row["lastVerifyError"].ShouldBeNull();
            row["provider"].ShouldBeNull();
            row["source"]!.GetValue<string>().ShouldBe("org");
            row["hasToken"]!.GetValue<bool>().ShouldBeTrue();
            row["insecure"]!.GetValue<bool>().ShouldBeFalse();
            row["updatedBy"]!.GetValue<string>().ShouldBe(OrgAdmin);
            row["version"]!.GetValue<int>().ShouldBe(1);
            row["updatedAtUtc"].ShouldNotBeNull();
            rows[1]!["hasToken"]!.GetValue<bool>().ShouldBeFalse();

            list.Text.ShouldNotContain(Token);
            list.Text.ShouldNotContain(stored.ProtectedToken!);
            list.Text.ShouldNotContain("https://");
            list.Text.ShouldNotContain("private");
            list.Text.ShouldNotContain("protectedToken", Case.Insensitive);
        }
    }

    [Test]
    public async Task TheList_IsRefusedToAReaderAndAnOutsider_AndAnAnonymousCallerIsNotSignedIn_AndAnUnknownOrganizationIs404()
    {
        var org = await _world.NewOrganizationAsync();

        (await _world.GetAsync(Route(org), Reader)).Status.ShouldBe(403);
        (await _world.GetAsync(Route(org), Outsider)).Status.ShouldBe(403);
        (await _world.GetAsync(Route(org), null)).Status.ShouldBe(401);
        (await _world.GetAsync(Route("no-such-org"), Writer)).Status.ShouldBe(404);
    }

    // ---- Create ----

    [Test]
    public async Task AnAdministrator_AddsAVerifiedNode_Answered201_WithAnIdOfTheServersMaking_AndTheTokenIsStoredEncrypted()
    {
        var org = await _world.NewOrganizationAsync();
        var host = "secret-host.example";

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin,
            $$"""{"title":"  Lightning ","url":"HTTPS://Secret-Host.example:443/private/path/","token":" {{Token}} "}""");

        reply.Status.ShouldBe(201, reply.Text);
        var id = reply.Json["nodeId"]!.GetValue<string>();
        id.ShouldMatch("^o_[a-z2-7]{16}$");
        reply.Json["title"]!.GetValue<string>().ShouldBe("Lightning");
        reply.Json["displayHost"]!.GetValue<string>().ShouldBe(host);
        reply.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["version"]!.GetValue<int>().ShouldBe(1);
        reply.Text.ShouldNotContain(Token);
        reply.Text.ShouldNotContain("private");

        var row = (await _world.RowAsync(org, id))!;
        row.Url.ShouldBe("https://secret-host.example/private/path");
        row.TitleKey.ShouldBe("lightning");
        row.ProtectedToken.ShouldNotBeNull().ShouldNotContain(Token);
        row.CreatedBy.ShouldBe(OrgAdmin);
        row.VerifiedAtUtc.ShouldNotBeNull();
        row.VerifyError.ShouldBeNull();

        // The probe went to the canonical URL with the token the admin pasted, trimmed
        _world.LastProbe.Url.ShouldBe("https://secret-host.example/private/path");
        _world.LastProbe.Token.ShouldBe(Token);
        _world.LastProbe.Guarded.ShouldBeTrue();
    }

    [Test]
    public async Task OnlyAnAdministratorOfTheOrganizationAddsANode()
    {
        var org = await _world.NewOrganizationAsync();

        foreach (var user in new[] { Writer, Reader, Outsider })
            (await _world.CreateAsync(org, "Nope", _world.NewHost(), user: user)).Status.ShouldBe(403, user);
        (await _world.CreateAsync(org, "Nope", _world.NewHost(), user: null)).Status.ShouldBe(401);
        (await _world.CreateAsync("no-such-org", "Nope", _world.NewHost())).Status.ShouldBe(404);
        (await _world.CreateAsync(org, "Owner's", _world.NewHost(), user: Owner)).Status.ShouldBe(201);
        (await _world.CreateAsync(org, "Instance admin's", _world.NewHost(), user: InstanceAdmin)).Status.ShouldBe(201);
        (await _world.RowsAsync(org)).Count.ShouldBe(2);
    }

    [Test]
    public async Task ABodyThatIsRefused_NamesTheFieldsAtOnce_AndStoresNothing()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin,
            $$"""{"nodeId":"o_aaaaaaaaaaaaaaaa","title":"   ","url":"https://user:pw@x.example","token":"{{new string('t', 3000)}}","provider":"mystery"}""");

        reply.Status.ShouldBe(400, reply.Text);
        reply.Error("title").ShouldBe("Enter a name for the node.");
        reply.Error("url").ShouldBe(NodeSentences.BadUrl);
        reply.Error("token").ShouldBe("The token is too long.");
        reply.Error("provider").ShouldBe("Unknown provider.");
        reply.Error("nodeId").ShouldBe("The id of a node is made by the server.");
        (await _world.RowsAsync(org)).ShouldBeEmpty();
        _world.Probed.ShouldNotContain(p => p.Url.Contains("x.example"));
    }

    [Test]
    public async Task ATitleLongerThan100Characters_IsRefused_AndOneOf100IsKept()
    {
        var org = await _world.NewOrganizationAsync();

        var refused = await _world.CreateAsync(org, new string('t', 101), _world.NewHost());
        var kept = await _world.CreateAsync(org, new string('t', 100), _world.NewHost());

        refused.Status.ShouldBe(400);
        refused.Error("title").ShouldBe("The name is at most 100 characters.");
        kept.Status.ShouldBe(201);
    }

    [TestCase("ftp://node.example")]
    [TestCase("node.example")]
    [TestCase("https://node.example/?token=abc")]
    [TestCase("https://node.example/#top")]
    public async Task AUrlThatIsNoNodeUrl_IsRefusedWithTheSentenceOfTheForm_AndNothingIsDialed(string url)
    {
        var org = await _world.NewOrganizationAsync();
        var before = _world.Probed.Count;

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"X","url":"{{url}}"}""");

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe(NodeSentences.BadUrl);
        _world.Probed.Count.ShouldBe(before);
    }

    [Test]
    public async Task AnHttpUrl_IsRefusedWithTheHttpsSentence_ByDefault()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await _world.CreateAsync(org, "Lan", "10.0.0.7:3000", scheme: "http");

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe("Use an https URL: the token would travel unencrypted.");
        (await _world.RowsAsync(org)).ShouldBeEmpty();
    }

    [TestCase(200, "<html><body>hello</body></html>")]
    [TestCase(200, """{"version":"1.0"}""")]
    [TestCase(404, "")]
    [TestCase(418, "")]
    public async Task AUrlThatDoesNotAnswerAsANode_IsRefusedWithoutWritingAnything(int status, string body)
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.Answer(host, _ => Raw(status, body));

        var reply = await _world.CreateAsync(org, "Not a node", host);

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe("This URL does not answer as a NodeODX node.");
        (await _world.RowsAsync(org)).ShouldBeEmpty();
    }

    [Test]
    public async Task ARedirectToAnotherHost_AndAnAddressTheHubDoesNotDial_AreRefusedWithTheirOwnSentences()
    {
        var org = await _world.NewOrganizationAsync();
        var redirecting = _world.NewHost();
        var local = _world.NewHost();
        _world.Fail(redirecting, new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect));
        _world.Fail(local, new NodeOdxRefusedException(NodeOdxRefusal.PrivateNetwork));

        var redirect = await _world.CreateAsync(org, "Redirect", redirecting);
        var privateNetwork = await _world.CreateAsync(org, "Private", local);

        redirect.Status.ShouldBe(400);
        redirect.Error("url").ShouldBe("The node redirected to another host, which this Hub does not follow.");
        privateNetwork.Status.ShouldBe(400);
        privateNetwork.Error("url").ShouldBe("This address is on a private or local network, which this Hub does not allow.");
        (await _world.RowsAsync(org)).ShouldBeEmpty();
    }

    [Test]
    public async Task ANodeThatAnswersWithAnEmpty401_IsStoredAsRejectingTheToken_AndATimeoutAsUnreachable()
    {
        var org = await _world.NewOrganizationAsync();
        var lightning = _world.NewHost();
        var slow = _world.NewHost();
        _world.NeedsToken(lightning);
        _world.Fail(slow, new TaskCanceledException("the request timed out"));

        var rejected = await _world.CreateAsync(org, "Lightning", lightning);
        var unreachable = await _world.CreateAsync(org, "Slow", slow);

        rejected.Status.ShouldBe(201);
        rejected.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        rejected.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node rejected the token.");
        unreachable.Status.ShouldBe(201);
        unreachable.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        unreachable.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node could not be reached: timed out after 30 s.");
        var row = (await _world.RowAsync(org, unreachable.Json["nodeId"]!.GetValue<string>()))!;
        row.VerifiedAtUtc.ShouldBeNull();
        row.VerifyError.ShouldBe("The node could not be reached: timed out after 30 s.");
    }

    [Test]
    public async Task ATitleIsToldOncePerOrganization_WithoutRegardToCase_AndAnotherOrganizationMayUseIt()
    {
        var org = await _world.NewOrganizationAsync();
        var other = await _world.NewOrganizationAsync();
        (await _world.CreateAsync(org, "Studio", _world.NewHost())).Status.ShouldBe(201);

        var duplicate = await _world.CreateAsync(org, "  STUDIO ", _world.NewHost());

        duplicate.Status.ShouldBe(409);
        duplicate.Error("title").ShouldBe("A node with this name already exists in this organization.");
        (await _world.RowsAsync(org)).Count.ShouldBe(1);
        (await _world.CreateAsync(other, "Studio", _world.NewHost())).Status.ShouldBe(201);
    }

    [Test]
    public async Task TwoNodesMayShareAUrl_IfTheirTitlesDiffer()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();

        (await _world.CreateAsync(org, "Account A", host, Token)).Status.ShouldBe(201);
        (await _world.CreateAsync(org, "Account B", host, "another-token")).Status.ShouldBe(201);
    }

    [Test]
    public async Task TwoAdministratorsAddingTheSameTitleAtOnce_GetOne201_AndOne409()
    {
        var org = await _world.NewOrganizationAsync();
        var first = _world.NewHost();
        var second = _world.NewHost();

        var replies = await Task.WhenAll(
            _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"Same","url":"https://{{first}}"}"""),
            _world.SendAsync(HttpMethod.Post, Route(org), Owner, $$"""{"title":"Same","url":"https://{{second}}"}"""));

        replies.Select(r => r.Status).Order().ShouldBe([201, 409]);
        replies.Single(r => r.Status == 409).Error("title").ShouldNotBeNull();
        (await _world.RowsAsync(org)).Count.ShouldBe(1);
    }

    [Test]
    public async Task AnOrganizationAtItsLimit_IsRefusedWith409_AndOneBelowItIsNot()
    {
        var org = await _world.NewOrganizationAsync();
        for (var i = 1; i <= 3; i++)
            (await _world.CreateAsync(org, $"Node {i}", _world.NewHost())).Status.ShouldBe(201);
        (await _world.CreateAsync(org, "Node 4", _world.NewHost())).Status.ShouldBe(201);

        var refused = await _world.CreateAsync(org, "Node 5", _world.NewHost());

        refused.Status.ShouldBe(409);
        refused.Json["detail"]!.GetValue<string>().ShouldBe("This organization has reached the limit of 4 processing nodes.");
        (await _world.RowsAsync(org)).Count.ShouldBe(4);
    }

    [Test]
    public async Task TwoAddsForTheLastPlace_WhoseProbesRunAtOnce_GetOne201_AndOne409()
    {
        var org = await _world.NewOrganizationAsync();
        for (var i = 1; i <= 3; i++)
            (await _world.CreateAsync(org, $"Node {i}", _world.NewHost())).Status.ShouldBe(201);
        var first = _world.NewHost();
        var second = _world.NewHost();
        // Neither probe answers before both adds counted 3 nodes and probe
        _world.HoldUntilAllProbed(first, second);

        var replies = await Task.WhenAll(
            _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"Node A","url":"https://{{first}}"}"""),
            _world.SendAsync(HttpMethod.Post, Route(org), Owner, $$"""{"title":"Node B","url":"https://{{second}}"}"""));

        replies.Select(r => r.Status).Order().ShouldBe([201, 409], ignoreOrder: false, customMessage: string.Join(" | ", replies.Select(r => r.Text)));
        replies.Single(r => r.Status == 409).Json["detail"]!.GetValue<string>()
            .ShouldBe("This organization has reached the limit of 4 processing nodes.");
        (await _world.RowsAsync(org)).Count.ShouldBe(4);
    }

    [Test]
    public async Task TwoAddsForTheLastPlace_ThroughTwoSpellingsOfTheOrganization_GetOne201_AndOne409()
    {
        // The host lowercases the slug of a route before anything reads it. An add does not count on that: it counts and holds
        // the limit by the slug the organization is stored with, so even a slug that reaches it as it was typed, which MySQL
        // finds in any letter case, is the same organization. This host is made to behave so: the route values stay as they
        // were sent and the lookup of an organization ignores the letter case
        using var world = await StartAsync(new Dictionary<string, string>
        {
            ["AppSettings:ProcessingPlatform:MaxNodesPerOrganization"] = "4"
        }, services =>
        {
            services.RemoveAll<LowercaseSlugRouteValuesMiddleware>();
            services.AddTransient(typeof(LowercaseSlugRouteValuesMiddleware), _ => new RouteValuesAsSent());
            services.RemoveAll<IDatasetResolver>();
            services.AddScoped<DatasetResolver>();
            services.AddScoped<IDatasetResolver>(sp => new LetterCaseBlindResolver(sp.GetRequiredService<DatasetResolver>()));
        });
        var org = await world.NewOrganizationAsync();
        for (var i = 1; i <= 3; i++)
            (await world.CreateAsync(org, $"Node {i}", world.NewHost())).Status.ShouldBe(201);
        var first = world.NewHost();
        var second = world.NewHost();
        world.HoldUntilAllProbed(first, second);

        var replies = await Task.WhenAll(
            world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"Node A","url":"https://{{first}}"}"""),
            world.SendAsync(HttpMethod.Post, Route(org.ToUpperInvariant()), Owner, $$"""{"title":"Node B","url":"https://{{second}}"}"""));

        replies.Select(r => r.Status).Order().ShouldBe([201, 409], ignoreOrder: false, customMessage: string.Join(" | ", replies.Select(r => r.Text)));
        replies.Single(r => r.Status == 409).Json["detail"]!.GetValue<string>()
            .ShouldBe("This organization has reached the limit of 4 processing nodes.");
        var rows = await world.RowsAsync(org);
        rows.Count.ShouldBe(4);
        rows.ShouldAllBe(r => r.OrgSlug == org, "a node is stored under the organization's own slug");
    }

    [Test]
    public async Task ARouteThatSpellsTheOrganizationInCapitals_AddsToTheOrganization_UnderItsOwnSlug()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await _world.CreateAsync(org.ToUpperInvariant(), "Node", _world.NewHost());

        reply.Status.ShouldBe(201, reply.Text);
        (await _world.RowsAsync(org)).Single().OrgSlug.ShouldBe(org);
    }

    // ---- Update ----

    [Test]
    public async Task AnEditThatLeavesTheUrlAndTheTokenAlone_KeepsTheTokenAndTheState_ProbesNothing_AndIsNotRateLimited()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.NeedsToken(host);
        var created = await _world.CreateAsync(org, "Lightning", host, Token);
        var id = created.Json["nodeId"]!.GetValue<string>();
        var before = (await _world.RowAsync(org, id))!;
        var probes = _world.Probed.Count;

        // Two edits at once: no probe, so no permit
        var renamed = await Put(org, id, """{"version":1,"title":"Lightning (team)"}""");
        var retitled = await Put(org, id, """{"version":2,"title":"Lightning (team B)"}""");

        renamed.Status.ShouldBe(200, renamed.Text);
        renamed.Json["version"]!.GetValue<int>().ShouldBe(2);
        retitled.Status.ShouldBe(200, retitled.Text);
        retitled.Json["version"]!.GetValue<int>().ShouldBe(3);
        retitled.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        retitled.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        _world.Probed.Count.ShouldBe(probes);
        var after = (await _world.RowAsync(org, id))!;
        after.ProtectedToken.ShouldBe(before.ProtectedToken);
        after.VerifiedAtUtc.ShouldBe(before.VerifiedAtUtc);
        after.Title.ShouldBe("Lightning (team B)");
        after.TitleKey.ShouldBe("lightning (team b)");
    }

    [Test]
    public async Task AnEditWithNothingToChange_StillAddsOneToTheVersion()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Plain", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        var reply = await Put(org, id, """{"version":1}""");

        reply.Status.ShouldBe(200);
        reply.Json["version"]!.GetValue<int>().ShouldBe(2);
    }

    [Test]
    public async Task ANullToken_RemovesIt_AndTheProbeRunsWithoutOne_StoringWhatTheNodeSays()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.NeedsToken(host);
        var id = (await _world.CreateAsync(org, "Lightning", host, Token)).Json["nodeId"]!.GetValue<string>();

        var reply = await Put(org, id, """{"version":1,"token":null}""");

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["hasToken"]!.GetValue<bool>().ShouldBeFalse();
        reply.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        reply.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node rejected the token.");
        _world.LastProbe.Token.ShouldBeNull();
        (await _world.RowAsync(org, id))!.ProtectedToken.ShouldBeNull();
    }

    [Test]
    public async Task ANewToken_ReplacesTheOldOne_AndTheProbeUsesIt_ForTheUrlThatWasStored()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.NeedsToken(host);
        var id = (await _world.CreateAsync(org, "Lightning", host)).Json["nodeId"]!.GetValue<string>();

        var reply = await Put(org, id, $$"""{"version":1,"token":"fresh-token"}""");

        reply.Status.ShouldBe(200);
        reply.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        _world.LastProbe.Token.ShouldBe("fresh-token");
        _world.LastProbe.Url.ShouldBe($"https://{host}");
    }

    [Test]
    public async Task ANewUrl_NeedsTheTokenAgain_SoTheStoredOneNeverGoesToAnotherAddress_AndTheNodeIsToldByItsNewHost()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Moving", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();
        var newHost = _world.NewHost();

        // The stored token is not sent to the new address: an administrator who never knew it would read it there
        var kept = await Put(org, id, $$"""{"version":1,"url":"https://{{newHost}}:8443/odx/"}""");
        kept.Status.ShouldBe(400);
        kept.Error("token").ShouldNotBeNull();
        _world.LastProbe.Url.ShouldNotContain(newHost);
        (await _world.RowAsync(org, id))!.Url.ShouldNotContain(newHost);

        var reply = await Put(org, id, $$"""{"version":1,"url":"https://{{newHost}}:8443/odx/","token":"entered-again"}""");

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["displayHost"]!.GetValue<string>().ShouldBe($"{newHost}:8443");
        _world.LastProbe.Url.ShouldBe($"https://{newHost}:8443/odx");
        _world.LastProbe.Token.ShouldBe("entered-again");
        (await _world.RowAsync(org, id))!.Url.ShouldBe($"https://{newHost}:8443/odx");
    }

    [Test]
    public async Task ANewUrlThatIsNoNode_IsRefused_AndTheRowStaysExactlyAsItWas()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Stays", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();
        var before = (await _world.RowAsync(org, id))!;
        var html = _world.NewHost();
        var redirecting = _world.NewHost();
        _world.Answer(html, _ => Raw(200, "<html>"));
        _world.Fail(redirecting, new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect));

        var notANode = await Put(org, id, $$"""{"version":1,"title":"Changed","url":"https://{{html}}","token":"t"}""");
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        var redirect = await Put(org, id, $$"""{"version":1,"url":"https://{{redirecting}}","token":"t"}""");

        notANode.Status.ShouldBe(400);
        notANode.Error("url").ShouldBe(NodeSentences.NotNode);
        redirect.Status.ShouldBe(400);
        redirect.Error("url").ShouldBe(NodeSentences.Redirect);
        var after = (await _world.RowAsync(org, id))!;
        after.Title.ShouldBe(before.Title);
        after.Url.ShouldBe(before.Url);
        after.Version.ShouldBe(1);
        after.ProtectedToken.ShouldBe(before.ProtectedToken);
    }

    [Test]
    public async Task AStaleVersion_IsRefusedWith409_AndWritesNothing_AndOfTwoAdministratorsThatReadTheSameVersionOneWins()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Shared", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        var first = await Put(org, id, """{"version":1,"title":"By admin"}""", OrgAdmin);
        var second = await Put(org, id, """{"version":1,"title":"By owner"}""", Owner);

        first.Status.ShouldBe(200);
        first.Json["version"]!.GetValue<int>().ShouldBe(2);
        second.Status.ShouldBe(409);
        second.Json["errors"].ShouldBeNull();
        var row = (await _world.RowAsync(org, id))!;
        row.Title.ShouldBe("By admin");
        row.Version.ShouldBe(2);
        row.UpdatedBy.ShouldBe(OrgAdmin);
    }

    [Test]
    public async Task TwoChangesThatNameTheSameVersionAtOnce_GetOne200_AndOne409()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Race", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        var replies = await Task.WhenAll(
            Put(org, id, """{"version":1,"title":"One"}""", OrgAdmin),
            Put(org, id, """{"version":1,"title":"Two"}""", Owner));

        replies.Select(r => r.Status).Order().ShouldBe([200, 409]);
        (await _world.RowAsync(org, id))!.Version.ShouldBe(2);
    }

    [Test]
    public async Task AChangeWithoutAVersion_IsRefused_AndATitleThatIsTakenIs409WithItsField()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "One", _world.NewHost())).Json["nodeId"]!.GetValue<string>();
        await _world.CreateAsync(org, "Two", _world.NewHost());

        var noVersion = await Put(org, id, """{"title":"Three"}""");
        var taken = await Put(org, id, """{"version":1,"title":"two"}""");
        var same = await Put(org, id, """{"version":1,"title":"ONE"}""");

        noVersion.Status.ShouldBe(400);
        noVersion.Error("version").ShouldNotBeNull();
        taken.Status.ShouldBe(409);
        taken.Error("title").ShouldBe("A node with this name already exists in this organization.");
        same.Status.ShouldBe(200, "a node does not clash with itself");
    }

    [Test]
    public async Task OnlyAnAdministratorChangesANode()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Mine", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        foreach (var user in new[] { Writer, Reader, Outsider })
            (await Put(org, id, """{"version":1,"title":"X"}""", user)).Status.ShouldBe(403, user);
        (await Put(org, id, """{"version":1,"title":"X"}""", null)).Status.ShouldBe(401);
        (await _world.RowAsync(org, id))!.Title.ShouldBe("Mine");
    }

    [Test]
    public async Task TheTokenOfAnUpdate_IsText_OrNull_OrLeftOut()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Mine", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();

        var number = await Put(org, id, """{"version":1,"token":5}""");
        var blank = await Put(org, id, """{"version":1,"token":"  "}""");

        number.Status.ShouldBe(400);
        number.Error("token").ShouldBe("The token is text.");
        blank.Status.ShouldBe(400);
        blank.Error("token").ShouldNotBeNull();
        (await _world.RowAsync(org, id))!.Version.ShouldBe(1);
    }

    // ---- The probe limit ----

    [Test]
    public async Task AChangeThatProbesAHostTwiceInTheInterval_IsRefusedWith429AndTheWait_AndWritesNothing()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Probed", host)).Json["nodeId"]!.GetValue<string>();

        var first = await Put(org, id, """{"version":1,"token":"one"}""");
        var second = await Put(org, id, """{"version":2,"token":"two"}""");

        first.Status.ShouldBe(200);
        second.Status.ShouldBe(429);
        int.Parse(second.Header("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture).ShouldBeInRange(1, 10);
        (await _world.RowAsync(org, id))!.Version.ShouldBe(2);

        _world.Time.Advance(TimeSpan.FromSeconds(11));
        (await Put(org, id, """{"version":2,"token":"two"}""")).Status.ShouldBe(200);
    }

    [Test]
    public async Task ARefusalOfTheUrlRules_ConsumesNoPermit_SoTheProbeThatFollowsIsNotLimited()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();

        var refused = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"A","url":"http://{{host}}"}""");
        var accepted = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"A","url":"https://{{host}}"}""");

        refused.Status.ShouldBe(400);
        accepted.Status.ShouldBe(201, accepted.Text);
    }

    [Test]
    public async Task APermitIsPerUserAndPerHost()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();

        var admin = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"A","url":"https://{{host}}"}""");
        var owner = await _world.SendAsync(HttpMethod.Post, Route(org), Owner, $$"""{"title":"B","url":"https://{{host}}"}""");
        var again = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"C","url":"https://{{host}}"}""");
        var elsewhere = await _world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"D","url":"https://{{_world.NewHost()}}"}""");

        admin.Status.ShouldBe(201);
        owner.Status.ShouldBe(201);
        again.Status.ShouldBe(429);
        elsewhere.Status.ShouldBe(201);
    }

    // ---- Delete ----

    [Test]
    public async Task AnAdministrator_RemovesANode_WithoutABodyOrWithAnEmptyObject_AndASecondRemovalIs404()
    {
        var org = await _world.NewOrganizationAsync();
        var first = (await _world.CreateAsync(org, "One", _world.NewHost())).Json["nodeId"]!.GetValue<string>();
        var second = (await _world.CreateAsync(org, "Two", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        var withObject = await _world.SendAsync(HttpMethod.Delete, Route(org, first), OrgAdmin, "{}");
        var withoutBody = await _world.SendAsync(HttpMethod.Delete, Route(org, second), OrgAdmin);
        var again = await _world.SendAsync(HttpMethod.Delete, Route(org, first), OrgAdmin, "{}");

        withObject.Status.ShouldBe(204);
        withoutBody.Status.ShouldBe(204);
        again.Status.ShouldBe(404);
        again.Json["detail"]!.GetValue<string>().ShouldBe(NotConfigured(first));
        (await _world.RowsAsync(org)).ShouldBeEmpty();
    }

    [Test]
    public async Task OnlyAnAdministratorRemovesANode()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Mine", _world.NewHost())).Json["nodeId"]!.GetValue<string>();

        foreach (var user in new[] { Writer, Reader, Outsider })
            (await _world.SendAsync(HttpMethod.Delete, Route(org, id), user, "{}")).Status.ShouldBe(403, user);
        (await _world.SendAsync(HttpMethod.Delete, Route(org, id), null, "{}")).Status.ShouldBe(401);
        (await _world.RowsAsync(org)).Count.ShouldBe(1);
    }

    // ---- An id that is not ours is an id that does not exist ----

    [Test]
    public async Task AnIdOfAnotherOrganization_OfADeletedNode_AndARandomOne_AnswerTheSame404_OnEveryRouteOfANode()
    {
        var org = await _world.NewOrganizationAsync();
        var other = await _world.NewOrganizationAsync();
        var foreign = (await _world.CreateAsync(other, "Foreign", "secret-host.example", Token)).Json["nodeId"]!.GetValue<string>();
        var deleted = (await _world.CreateAsync(org, "Deleted", _world.NewHost())).Json["nodeId"]!.GetValue<string>();
        await _world.SendAsync(HttpMethod.Delete, Route(org, deleted), OrgAdmin, "{}");
        var random = OrganizationNodeStore.NewId();

        foreach (var id in new[] { foreign, deleted, random })
        {
            var replies = new[]
            {
                await Put(org, id, """{"version":1,"title":"X"}"""),
                await _world.SendAsync(HttpMethod.Delete, Route(org, id), OrgAdmin, "{}"),
                await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer),
                await _world.GetAsync(Route(org, id + "/options"), Writer),
                await _world.GetAsync(Route(org, id + "/status"), Writer)
            };

            foreach (var reply in replies)
            {
                reply.Status.ShouldBe(404, $"{id}: {reply.Text}");
                reply.Json["detail"]!.GetValue<string>().ShouldBe(NotConfigured(id));
                reply.Text.ShouldNotContain("secret-host");
                reply.Text.ShouldNotContain(Token);
            }
        }

        (await _world.RowAsync(other, foreign))!.Version.ShouldBe(1);
    }

    // ---- Test ----

    [Test]
    public async Task ATestByAWriteMember_StoresWhatTheNodeSays_WithoutChangingTheVersion_AndRecoversAnUnreachableNode()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.Fail(host, new HttpRequestException("connection refused", null, null));
        var id = (await _world.CreateAsync(org, "Flaky", host)).Json["nodeId"]!.GetValue<string>();
        (await _world.RowAsync(org, id))!.VerifyError.ShouldBe("The node could not be reached: connection refused.");
        _world.Answer(host, _ => Verified);

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["lastVerifyError"].ShouldBeNull();
        var row = (await _world.RowAsync(org, id))!;
        row.VerifiedAtUtc.ShouldNotBeNull();
        row.VerifyError.ShouldBeNull();
        row.Version.ShouldBe(1);
        row.UpdatedBy.ShouldBe(OrgAdmin);
    }

    [Test]
    public async Task ATestOfANodeThatNowRejectsItsToken_StoresTheSentence_AndAnswers200()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Lightning", host, Token)).Json["nodeId"]!.GetValue<string>();
        _world.NeedsToken(host);
        _world.Answer(host, _ => Raw(401));

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), OrgAdmin);

        reply.Status.ShouldBe(200);
        reply.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        reply.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node rejected the token.");
        (await _world.RowAsync(org, id))!.VerifyError.ShouldBe("The node rejected the token.");
        _world.LastProbe.Token.ShouldBe(Token);
    }

    [Test]
    public async Task ATestWhoseProbeIsNoNodeOrARedirect_IsToldToTheCaller_AndChangesNothing()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Was fine", host)).Json["nodeId"]!.GetValue<string>();
        var before = (await _world.RowAsync(org, id))!;
        _world.Answer(host, _ => Raw(200, "<html>"));

        var notANode = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        _world.Fail(host, new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect));
        var redirect = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);

        notANode.Status.ShouldBe(200);
        notANode.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        notANode.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.NotNode);
        redirect.Status.ShouldBe(200);
        redirect.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.Redirect);
        var after = (await _world.RowAsync(org, id))!;
        after.VerifiedAtUtc.ShouldBe(before.VerifiedAtUtc);
        after.VerifyError.ShouldBeNull();
    }

    [Test]
    public async Task ATestWhoseRowChangedWhileItWasProbed_DoesNotWriteItsResult()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Racing", host)).Json["nodeId"]!.GetValue<string>();

        // An administrator changes the node while the probe is in flight
        _world.Answer(host, _ =>
        {
            var edit = Put(org, id, """{"version":1,"title":"Renamed meanwhile"}""").GetAwaiter().GetResult();
            edit.Status.ShouldBe(200);
            return Raw(401);
        });

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);

        reply.Status.ShouldBe(200);
        reply.Json["lastVerifyError"]!.GetValue<string>().ShouldBe("The node rejected the token.");
        var row = (await _world.RowAsync(org, id))!;
        row.Title.ShouldBe("Renamed meanwhile");
        row.Version.ShouldBe(2);
        row.VerifiedAtUtc.ShouldNotBeNull("the result describes a node that no longer exists as it was probed");
        row.VerifyError.ShouldBeNull();
    }

    [Test]
    public async Task TheTestRoute_ServesTheNodesOfTheOrganizationOnly_ToWriteMembersOnly_AndIsRateLimited()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Mine", host)).Json["nodeId"]!.GetValue<string>();

        (await _world.SendAsync(HttpMethod.Post, Route(org, "cfg/test"), Writer)).Status.ShouldBe(404);
        (await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Reader)).Status.ShouldBe(403);
        (await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Outsider)).Status.ShouldBe(403);
        (await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), null)).Status.ShouldBe(401);

        (await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer)).Status.ShouldBe(200);
        var limited = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);
        limited.Status.ShouldBe(429);
        limited.Header("Retry-After").ShouldNotBeNull();
    }

    [Test]
    public async Task AUrlTheRulesNoLongerAllow_IsRefusedByTheTest_BeforeAnythingIsDialed()
    {
        var org = await _world.NewOrganizationAsync();
        var id = await _world.SeedNodeAsync(org, "Plain http", "http://10.0.0.7:3000");
        var before = _world.Probed.Count;

        var reply = await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);

        reply.Status.ShouldBe(400);
        reply.Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.HttpsRequired);
        _world.Probed.Count.ShouldBe(before);
    }

    // ---- Options and status ----

    [Test]
    public async Task TheOptionsOfANode_AreReadFromTheNodeWithItsToken_AndTheirHelpIsWrittenOut()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Lightning", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();
        NodeOdxEndpoint? asked = null;
        _world.Node.Setup(n => n.GetOptionsAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<System.Threading.CancellationToken>()))
            .Returns<NodeOdxEndpoint, System.Threading.CancellationToken>((endpoint, _) =>
            {
                asked = endpoint;
                return Task.FromResult<IReadOnlyList<NodeOdxOption>>(
                    [new NodeOdxOption("dem-resolution", "float", "cm/pixel", "Resolution (default: %(default)s)", 5.0)]);
            });

        var reply = await _world.GetAsync(Route(org, id + "/options"), Writer);

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json[0]!["name"]!.GetValue<string>().ShouldBe("dem-resolution");
        reply.Json[0]!["help"]!.GetValue<string>().ShouldBe("Resolution (default: 5)");
        asked!.Guarded.ShouldBeTrue();
        asked.Token.ShouldBe(Token);
        reply.Text.ShouldNotContain(Token);
        (await _world.GetAsync(Route(org, id + "/options"), Reader)).Status.ShouldBe(403);
    }

    [Test]
    public async Task TheOptionsAndTheStatusOfAConfiguredNode_AreServedThroughTheOrganizationToo()
    {
        var org = await _world.NewOrganizationAsync();
        NodeOdxEndpoint? asked = null;
        _world.Node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<System.Threading.CancellationToken>()))
            .Returns<NodeOdxEndpoint, System.Threading.CancellationToken>((endpoint, _) =>
            {
                asked = endpoint;
                return Task.FromResult(new NodeOdxInfo("2.4.0", 3, 2, "odx", "3.5"));
            });

        var status = await _world.GetAsync(Route(org, "CFG/status"), Writer);

        status.Status.ShouldBe(200, status.Text);
        status.Json["id"]!.GetValue<string>().ShouldBe("cfg");
        status.Json["reachable"]!.GetValue<bool>().ShouldBeTrue();
        status.Json["taskQueueCount"]!.GetValue<int>().ShouldBe(3);
        asked!.Guarded.ShouldBeFalse();
    }

    [Test]
    public async Task TheStatusOfADeadNode_IsReportedNotThrown_WithASentenceThatNeverEchoesTheExceptionOrTheToken()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Lightning", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();
        _world.Node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<System.Threading.CancellationToken>()))
            .ThrowsAsync(new HttpRequestException($"Failed at https://x.example/info?token={Token}: boom"));

        var down = await _world.GetAsync(Route(org, id + "/status"), Writer);
        _world.Node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<System.Threading.CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Response status code does not indicate success: 401 (Unauthorized).",
                null, System.Net.HttpStatusCode.Unauthorized));
        var rejected = await _world.GetAsync(Route(org, id + "/status"), Writer);

        down.Status.ShouldBe(200);
        down.Json["reachable"]!.GetValue<bool>().ShouldBeFalse();
        down.Json["errorMessage"]!.GetValue<string>().ShouldStartWith("The node could not be reached:");
        down.Text.ShouldNotContain(Token);
        down.Text.ShouldNotContain("boom");
        down.Text.ShouldNotContain("x.example");
        rejected.Json["errorMessage"]!.GetValue<string>().ShouldBe("The node rejected the token.");
    }

    [Test]
    public async Task TheOptionsOfANodeThatFails_AreToldWithASentence_NeverTheTextOfTheException()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Lightning", _world.NewHost(), Token)).Json["nodeId"]!.GetValue<string>();
        _world.Node.Setup(n => n.GetOptionsAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<System.Threading.CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Response status code does not indicate success: 401 (Unauthorized).",
                null, System.Net.HttpStatusCode.Unauthorized));

        var reply = await _world.GetAsync(Route(org, id + "/options"), Writer);

        reply.Status.ShouldBe(400);
        reply.Json["detail"]!.GetValue<string>().ShouldBe("The node rejected the token.");
    }

    [Test]
    public async Task OptionsAndStatus_OfARowTheRulesNoLongerAllow_AreRefused_WithoutDialingTheHost()
    {
        var org = await _world.NewOrganizationAsync();
        var id = await _world.SeedNodeAsync(org, "Plain http", "http://10.0.0.7:3000");
        _world.Node.Invocations.Clear();

        var options = await _world.GetAsync(Route(org, id + "/options"), Writer);
        var status = await _world.GetAsync(Route(org, id + "/status"), Writer);

        options.Status.ShouldBe(400);
        status.Status.ShouldBe(400);
        options.Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.HttpsRequired);
        _world.Node.Invocations.ShouldBeEmpty();
    }

    // ---- What is logged ----

    [Test]
    public async Task EveryOutcome_IsLoggedAtInformation_WithTheOrganizationTheNodeAndTheHost_NeverTheUrlOrTheToken()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        _world.Logs.Clear();

        var id = (await _world.CreateAsync(org, "Logged", host, Token)).Json["nodeId"]!.GetValue<string>();
        await Put(org, id, """{"version":1,"title":"Logged again"}""");
        await _world.SendAsync(HttpMethod.Post, Route(org, id + "/test"), Writer);
        await _world.SendAsync(HttpMethod.Delete, Route(org, id), OrgAdmin, "{}");

        var lines = _world.Logs.Records.Where(r => r.Category.Contains("Processing", StringComparison.Ordinal)
                                                   || r.Category.Contains("OrganizationNode", StringComparison.Ordinal)).ToList();
        string[] messages = [.. lines.Select(l => l.Message)];
        messages.ShouldContain(m => m.StartsWith("Probe of a processing node") && m.Contains("Verified") && m.Contains(org) && m.Contains(host));
        messages.ShouldContain(m => m.StartsWith("Processing node added to organization") && m.Contains(id) && m.Contains(host));
        messages.ShouldContain(m => m.StartsWith("Processing node of organization") && m.Contains("changed") && m.Contains(id));
        messages.ShouldContain(m => m.StartsWith("Processing node of organization") && m.Contains("tested") && m.Contains(id));
        messages.ShouldContain(m => m.StartsWith("Processing node removed from organization") && m.Contains(id));
        lines.ShouldAllBe(l => l.Level == LogLevel.Information);

        foreach (var record in _world.Logs.Records)
        {
            record.Message.ShouldNotContain(Token);
            record.Message.ShouldNotContain("token=", Case.Insensitive);
            record.Message.ShouldNotContain($"https://{host}");
        }
    }

    /// <summary>A host step that leaves the route values as they were sent, in place of the one that lowercases the slugs.</summary>
    private sealed class RouteValuesAsSent : IMiddleware
    {
        public Task InvokeAsync(HttpContext context, RequestDelegate next) => next(context);
    }

    /// <summary>The lookup of an organization as MySQL makes it: its slug in any letter case finds it.</summary>
    private sealed class LetterCaseBlindResolver(IDatasetResolver inner) : IDatasetResolver
    {
        public Task<Organization?> GetOrganizationAsync(string orgSlug, bool safe = false, bool withTracking = false,
            bool withDatasets = false, CancellationToken ct = default) =>
            inner.GetOrganizationAsync(orgSlug.ToLowerInvariant(), safe, withTracking, withDatasets, ct);

        public Task<Dataset?> GetDatasetAsync(string orgSlug, string dsSlug, bool safe = false, bool withTracking = false,
            CancellationToken ct = default) =>
            inner.GetDatasetAsync(orgSlug.ToLowerInvariant(), dsSlug, safe, withTracking, ct);

        public Task<string> GetFreeOrganizationSlugAsync(string orgName, CancellationToken ct = default) =>
            inner.GetFreeOrganizationSlugAsync(orgName, ct);
    }
}
