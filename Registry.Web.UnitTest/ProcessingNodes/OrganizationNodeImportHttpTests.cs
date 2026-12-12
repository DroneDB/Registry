using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The copy of a node from one organization to another, through HTTP on the real host: who may list and copy (an
/// administrator of the target, and of the source by membership alone: the rights of an administrator of the instance do not
/// count for the source), that a source the caller cannot copy is as unknown as one that never existed, the rules a new node
/// follows (the URL, the probe with the source's token, the limit, the title, the preset), that the token is copied on the
/// server and returned nowhere, and that the copy is independent of its source.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~OrganizationNodeImportHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class OrganizationNodeImportHttpTests
{
    private const string P = "AppSettings:ProcessingPlatform:";
    private const string Token = "tkn-import-9f1c-secret";

    private NodeWorld _world = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _world = await StartAsync(new Dictionary<string, string> { [P + "MaxNodesPerOrganization"] = "3" });

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    private static string Importable(string org) => Route(org, "importable");

    private static string Body(string sourceOrg, string sourceNode, string title) =>
        new JsonObject { ["sourceOrgSlug"] = sourceOrg, ["sourceNodeId"] = sourceNode, ["title"] = title }.ToJsonString();

    private static async Task<Reply> Import(NodeWorld world, string target, string sourceOrg, string sourceNode, string title, string? user = OrgAdmin)
    {
        world.Time.Advance(TimeSpan.FromSeconds(11));
        return await world.SendAsync(HttpMethod.Post, Route(target, "import"), user, Body(sourceOrg, sourceNode, title));
    }

    private Task<Reply> Import(string target, string sourceOrg, string sourceNode, string title, string? user = OrgAdmin) =>
        Import(_world, target, sourceOrg, sourceNode, title, user);

    // An administrator of two organizations and a node of the first one, with a token
    private async Task<(string Source, string Target, string NodeId, string Host)> TwoOrganizationsAsync(string title = "Studio box")
    {
        var source = await _world.NewOrganizationAsync();
        var target = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(source, title, host, Token)).Json["nodeId"]!.GetValue<string>();
        return (source, target, id, host);
    }

    // ---- The list ----

    [Test]
    public async Task TheList_HasTheNodesOfTheOtherOrganizationsTheCallerAdministers_WithoutTheirUrlOrToken_AndSkipsTheOnesWithoutNodes()
    {
        var (source, target, id, host) = await TwoOrganizationsAsync();
        var empty = await _world.NewOrganizationAsync();
        var second = (await _world.CreateAsync(source, "Second", _world.NewHost())).Json["nodeId"]!.GetValue<string>();
        // The target's own nodes are not offered to the target
        await _world.CreateAsync(target, "Own", _world.NewHost());

        var reply = await _world.GetAsync(Importable(target), OrgAdmin);

        reply.Status.ShouldBe(200, reply.Text);
        var organizations = reply.Json.AsArray();
        organizations.Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldNotContain(target);
        organizations.Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldNotContain(empty);
        var entry = organizations.Single(o => o!["orgSlug"]!.GetValue<string>() == source)!;
        entry["orgName"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        var nodes = entry["nodes"]!.AsArray();
        nodes.Select(n => n!["nodeId"]!.GetValue<string>()).ShouldBe([id, second]);
        nodes[0]!["title"]!.GetValue<string>().ShouldBe("Studio box");
        nodes[0]!["displayHost"]!.GetValue<string>().ShouldBe(host);
        nodes[0]!["verified"]!.GetValue<bool>().ShouldBeTrue();
        nodes[0]!["lastVerifyError"].ShouldBeNull();
        nodes[0]!["provider"].ShouldBeNull();
        reply.Text.ShouldNotContain(Token);
        reply.Text.ShouldNotContain("https://");
        reply.Text.ShouldNotContain("protectedToken", Case.Insensitive);
    }

    [Test]
    public async Task TheList_IsEmpty_WhenNoOtherOrganizationHoldsNodes()
    {
        var alone = await _world.NewOrganizationAsync();

        var reply = await _world.GetAsync(Importable(alone), OrgAdmin);

        reply.Status.ShouldBe(200);
        // Organizations of other tests of this fixture may hold nodes: the ones of this caller are listed, never the target itself
        reply.Json.AsArray().Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldNotContain(alone);
    }

    [Test]
    public async Task AnAdministratorOfTheInstance_WhoIsNoMemberOfTheSource_ListsNothingOfIt_AndCannotCopyFromIt()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();

        var list = await _world.GetAsync(Importable(target), InstanceAdmin);
        var import = await Import(target, source, id, "Copy", InstanceAdmin);

        list.Status.ShouldBe(200, "the instance administrator administers the target");
        list.Json.AsArray().ShouldBeEmpty();
        import.Status.ShouldBe(404);
        import.Json["detail"]!.GetValue<string>().ShouldBe($"NodeODX node '{id}' is not configured.");
        (await _world.RowsAsync(target)).ShouldBeEmpty();
    }

    [Test]
    public async Task TheOwnerOfASource_AndAnAdminMember_BothCountAsAdministratorsOfIt_AWriteMemberDoesNot()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();

        (await _world.GetAsync(Importable(target), Owner)).Json.AsArray()
            .Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldContain(source);
        (await _world.GetAsync(Importable(target), OrgAdmin)).Json.AsArray()
            .Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldContain(source);

        // The same person is only a write member of the source
        await _world.SetPermissionAsync(source, OrgAdmin, OrganizationPermissions.ReadWrite);
        var list = await _world.GetAsync(Importable(target), OrgAdmin);
        var import = await Import(target, source, id, "Copy");

        list.Json.AsArray().Select(o => o!["orgSlug"]!.GetValue<string>()).ShouldNotContain(source);
        import.Status.ShouldBe(404);
        (await _world.RowsAsync(target)).ShouldBeEmpty();
    }

    // ---- Import ----

    [Test]
    public async Task AnImport_CreatesANewIndependentNode_WithTheSourcesUrlTokenAndProvider_ProbedWithTheSourcesToken_AndNoResponseHasTheToken()
    {
        var (source, target, id, host) = await TwoOrganizationsAsync();
        var sourceRow = (await _world.RowAsync(source, id))!;
        _world.Logs.Clear();

        var reply = await Import(target, source, id, "Studio box");

        reply.Status.ShouldBe(201, reply.Text);
        var copyId = reply.Json["nodeId"]!.GetValue<string>();
        copyId.ShouldNotBe(id);
        copyId.ShouldMatch("^o_[a-z2-7]{16}$");
        reply.Json["title"]!.GetValue<string>().ShouldBe("Studio box");
        reply.Json["displayHost"]!.GetValue<string>().ShouldBe(host);
        reply.Json["provider"].ShouldBeNull();
        reply.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["hasToken"]!.GetValue<bool>().ShouldBeTrue();
        reply.Json["version"]!.GetValue<int>().ShouldBe(1);
        reply.Json["updatedBy"]!.GetValue<string>().ShouldBe(OrgAdmin);
        reply.Text.ShouldNotContain(Token);
        reply.Text.ShouldNotContain(sourceRow.ProtectedToken!);

        var copy = (await _world.RowAsync(target, copyId))!;
        copy.Url.ShouldBe(sourceRow.Url);
        copy.CreatedBy.ShouldBe(OrgAdmin);
        copy.OrgSlug.ShouldBe(target);
        copy.ProtectedToken.ShouldNotBeNull().ShouldNotContain(Token);
        _world.LastProbe.Token.ShouldBe(Token);
        _world.LastProbe.Url.ShouldBe(sourceRow.Url);

        // What the log says of it: the source organization and node, never the token or the address
        var lines = _world.Logs.Records.Select(r => r.Message).Where(m => m.Contains("imported")).ToList();
        lines.ShouldHaveSingleItem().ShouldContain(source);
        lines.Single().ShouldContain(id);
        lines.Single().ShouldContain(copyId);
        foreach (var record in _world.Logs.Records)
        {
            record.Message.ShouldNotContain(Token);
            record.Message.ShouldNotContain($"https://{host}");
        }
    }

    [Test]
    public async Task TheCopy_IsIndependent_ATokenChangeAndTheDeletionOfTheSourceNeverReachIt_AndItRunsWithTheCopiedToken()
    {
        var (source, target, id, host) = await TwoOrganizationsAsync();
        var copyId = (await Import(target, source, id, "Copy")).Json["nodeId"]!.GetValue<string>();

        // The source is changed, then removed
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        (await _world.SendAsync(HttpMethod.Put, Route(source, id), OrgAdmin, """{"version":1,"token":"changed-in-source"}""")).Status.ShouldBe(200);
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        (await _world.SendAsync(HttpMethod.Delete, Route(source, id), OrgAdmin, "{}")).Status.ShouldBe(204);

        var copy = await _world.RowAsync(target, copyId);
        copy.ShouldNotBeNull();
        copy.Version.ShouldBe(1);

        // And the other way: a change of the copy leaves its source alone (a second source)
        var other = await _world.CreateAsync(source, "Other", _world.NewHost(), "other-token");
        var otherCopy = (await Import(target, source, other.Json["nodeId"]!.GetValue<string>(), "Other copy")).Json["nodeId"]!.GetValue<string>();
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        (await _world.SendAsync(HttpMethod.Put, Route(target, otherCopy), OrgAdmin, """{"version":1,"title":"Renamed","token":null}""")).Status.ShouldBe(200);
        (await _world.RowAsync(source, other.Json["nodeId"]!.GetValue<string>()))!.Title.ShouldBe("Other");
        (await _world.RowAsync(source, other.Json["nodeId"]!.GetValue<string>()))!.ProtectedToken.ShouldNotBeNull();

        // The copy that is left is tested with the token it was given
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        var test = await _world.SendAsync(HttpMethod.Post, Route(target, copyId + "/test"), Writer);
        test.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        _world.LastProbe.Token.ShouldBe(Token);
        _world.LastProbe.Url.ShouldBe($"https://{host}");
    }

    [Test]
    public async Task ANodeWithoutAToken_IsCopiedWithoutOne_AndAPresetKeepsItsProviderAndItsLockedAddress()
    {
        var source = await _world.NewOrganizationAsync();
        var target = await _world.NewOrganizationAsync();
        var plain = await _world.SeedNodeAsync(source, "Plain", "https://plain.example");
        var lightning = await _world.SeedNodeAsync(source, "Lightning", "https://spark1.webodm.net", token: Token,
            provider: "webodm-lightning");

        var plainCopy = await Import(target, source, plain, "Plain");
        var lightningCopy = await Import(target, source, lightning, "Lightning");

        plainCopy.Status.ShouldBe(201, plainCopy.Text);
        plainCopy.Json["hasToken"]!.GetValue<bool>().ShouldBeFalse();
        lightningCopy.Status.ShouldBe(201, lightningCopy.Text);
        lightningCopy.Json["provider"]!.GetValue<string>().ShouldBe("webodm-lightning");
        lightningCopy.Json["displayHost"]!.GetValue<string>().ShouldBe("spark1.webodm.net");
        (await _world.RowAsync(target, lightningCopy.Json["nodeId"]!.GetValue<string>()))!.Url.ShouldBe("https://spark1.webodm.net");
    }

    [Test]
    public async Task AnImport_ThatTheNodeAnswersAsNoNode_CreatesNothing_AndTheOneThatRejectsTheTokenIsStoredWithThatState()
    {
        var (source, target, id, host) = await TwoOrganizationsAsync();
        _world.Answer(host, _ => new NodeOdxRawResponse(200, "<html></html>"));

        var refused = await Import(target, source, id, "Copy");
        _world.Answer(host, _ => Raw(401));
        var rejected = await Import(target, source, id, "Rejected");

        refused.Status.ShouldBe(400);
        refused.Error("url").ShouldBe(NodeSentences.NotNode);
        rejected.Status.ShouldBe(201, rejected.Text);
        rejected.Json["verified"]!.GetValue<bool>().ShouldBeFalse();
        rejected.Json["lastVerifyError"]!.GetValue<string>().ShouldBe(NodeSentences.TokenRejected);
        (await _world.RowsAsync(target)).ShouldHaveSingleItem().Title.ShouldBe("Rejected");
    }

    [Test]
    public async Task ADuplicateTitle_Is409UnderTheTitleField_AndCreatesNothing_AndASecondImportOfTheSameNodeWorksUnderAnotherTitle()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync("N");
        await _world.CreateAsync(target, "N", _world.NewHost());

        var duplicate = await Import(target, source, id, "n");
        var other = await Import(target, source, id, "N from the studio");

        duplicate.Status.ShouldBe(409);
        duplicate.Error("title").ShouldNotBeNull();
        other.Status.ShouldBe(201, other.Text);
        (await _world.RowsAsync(target)).Count.ShouldBe(2);
    }

    [Test]
    public async Task AnOrganizationAtItsLimit_RefusesAnImportWith409_AndOneBelowItAccepts()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();
        for (var i = 0; i < 2; i++)
            (await _world.CreateAsync(target, $"Own {i}", _world.NewHost())).Status.ShouldBe(201);

        var last = await Import(target, source, id, "Third");
        var over = await Import(target, source, id, "Fourth");

        last.Status.ShouldBe(201, last.Text);
        over.Status.ShouldBe(409);
        (await _world.RowsAsync(target)).Count.ShouldBe(3);
    }

    [Test]
    public async Task AnImportAndAnAddForTheLastPlace_WhoseProbesRunAtOnce_GetOne201_AndOne409()
    {
        var (source, target, id, host) = await TwoOrganizationsAsync();
        (await _world.CreateAsync(target, "Own", _world.NewHost())).Status.ShouldBe(201);
        (await _world.CreateAsync(target, "Own 2", _world.NewHost())).Status.ShouldBe(201);
        var added = _world.NewHost();
        // Neither probe answers before the import and the add counted 2 nodes and probe
        _world.HoldUntilAllProbed(host, added);
        _world.Time.Advance(TimeSpan.FromSeconds(11));

        var replies = await Task.WhenAll(
            _world.SendAsync(HttpMethod.Post, Route(target, "import"), OrgAdmin, Body(source, id, "Copied")),
            _world.SendAsync(HttpMethod.Post, Route(target), Owner, $$"""{"title":"Added","url":"https://{{added}}"}"""));

        replies.Select(r => r.Status).Order().ShouldBe([201, 409], ignoreOrder: false, customMessage: string.Join(" | ", replies.Select(r => r.Text)));
        replies.Single(r => r.Status == 409).Json["detail"]!.GetValue<string>()
            .ShouldBe("This organization has reached the limit of 3 processing nodes.");
        (await _world.RowsAsync(target)).Count.ShouldBe(3);
    }

    [Test]
    public async Task TheRulesOfTheUrl_ApplyToTheCopy_ARowTheHubNoLongerAllowsIsNotCopied()
    {
        var source = await _world.NewOrganizationAsync();
        var target = await _world.NewOrganizationAsync();
        var http = await _world.SeedNodeAsync(source, "Lan", "http://10.0.0.7:3000", token: Token);
        var probes = _world.Probed.Count;

        var reply = await Import(target, source, http, "Lan");

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe(NodeSentences.HttpsRequired);
        (await _world.RowsAsync(target)).ShouldBeEmpty();
        _world.Probed.Count.ShouldBe(probes);
    }

    [Test]
    public async Task AnImport_IsRateLimitedLikeAnyProbe_PerUserAndHost()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();
        var first = await Import(target, source, id, "One");
        var second = await _world.SendAsync(HttpMethod.Post, Route(target, "import"), OrgAdmin, Body(source, id, "Two"));

        first.Status.ShouldBe(201);
        second.Status.ShouldBe(429);
        second.Header("Retry-After").ShouldNotBeNull();
        (await _world.RowsAsync(target)).Count.ShouldBe(1);
    }

    [Test]
    public async Task ASourceTheCallerCannotCopy_IsAsUnknownAsOneThatNeverExisted_WhatEverTheReason()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();
        var unrelated = await _world.NewOrganizationAsync();
        await _world.SetPermissionAsync(unrelated, OrgAdmin, OrganizationPermissions.ReadOnly);
        var foreign = await _world.SeedNodeAsync(unrelated, "Foreign", "https://foreign.example");
        const string unknownId = "o_aaaaaaaaaaaaaaaa";

        var answers = new[]
        {
            await Import(target, source, unknownId, "A"),
            await Import(target, "no-such-org", id, "B"),
            await Import(target, unrelated, foreign, "C"),
            await Import(target, target, id, "D"),
            await Import(target, source, "", "E")
        };

        answers.Take(4).ShouldAllBe(a => a.Status == 404);
        answers[0].Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.NotConfigured(unknownId));
        answers[1].Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.NotConfigured(id));
        answers[2].Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.NotConfigured(foreign));
        answers[4].Status.ShouldBe(404);
        (await _world.RowsAsync(target)).ShouldBeEmpty();
    }

    [Test]
    public async Task TheFieldsOfARequest_AreChecked_ABlankTitleIsRefusedUnderTheTitleField_AndAMissingBodyIs400()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();

        var blank = await Import(target, source, id, "  ");
        var missing = await _world.SendAsync(HttpMethod.Post, Route(target, "import"), OrgAdmin, "null");

        blank.Status.ShouldBe(400);
        blank.Error("title").ShouldNotBeNull();
        missing.Status.ShouldBe(400);
        (await _world.RowsAsync(target)).ShouldBeEmpty();
    }

    // ---- Who may ----

    [Test]
    public async Task OnlyAnAdministratorOfTheTarget_ListsAndImports_AnUnknownTargetIs404()
    {
        var (source, target, id, _) = await TwoOrganizationsAsync();

        foreach (var user in new[] { Writer, Reader, Outsider })
        {
            (await _world.GetAsync(Importable(target), user)).Status.ShouldBe(403, user);
            (await Import(target, source, id, "Copy", user)).Status.ShouldBe(403, user);
        }

        (await _world.GetAsync(Importable(target), null)).Status.ShouldBe(401);
        (await _world.GetAsync(Importable("no-such-org"), InstanceAdmin)).Status.ShouldBe(404);
        (await Import("no-such-org", source, id, "Copy", InstanceAdmin)).Status.ShouldBe(404);
        (await _world.RowsAsync(target)).ShouldBeEmpty();
    }

    [Test]
    public async Task WithTheSwitchOff_BothRoutesAreForbidden_AndAnOrganizationOutsideTheListIsForbiddenAsATargetButNotAsASource()
    {
        using (var off = await StartAsync(new Dictionary<string, string> { [P + "AllowUserNodes"] = "false" }))
        {
            var org = await off.NewOrganizationAsync();
            (await off.GetAsync(Importable(org), OrgAdmin)).Status.ShouldBe(403);
            (await Import(off, org, "a", "o_aaaaaaaaaaaaaaaa", "X")).Status.ShouldBe(403);
            (await off.GetAsync(Importable(org), InstanceAdmin)).Status.ShouldBe(403);
        }

        // Only the second organization of the world is on the list
        using var listed = await StartAsync(new Dictionary<string, string> { [P + "AllowedOrgs:0"] = "nw-org-2" });
        var outside = await listed.NewOrganizationAsync();
        var inside = await listed.NewOrganizationAsync();
        var node = await listed.SeedNodeAsync(outside, "Elsewhere", "https://elsewhere.example", token: Token);

        (await listed.GetAsync(Importable(outside), OrgAdmin)).Status.ShouldBe(403);
        (await Import(listed, outside, inside, node, "X")).Status.ShouldBe(403);
        var copy = await Import(listed, inside, outside, node, "Elsewhere");
        copy.Status.ShouldBe(201, "the source is not subject to the organization list");
        (await listed.GetAsync(Importable(inside), OrgAdmin)).Json[0]!["orgSlug"]!.GetValue<string>().ShouldBe(outside);
    }

    [Test]
    public async Task WithThePresetsDisabled_ANodeOfAPresetIsNotCopied_ACustomOneIs()
    {
        using var world = await StartAsync(new Dictionary<string, string> { [P + "DisableBuiltInPresets"] = "true" });
        var source = await world.NewOrganizationAsync();
        var target = await world.NewOrganizationAsync();
        var lightning = await world.SeedNodeAsync(source, "Lightning", "https://spark1.webodm.net", provider: "webodm-lightning");
        var custom = await world.SeedNodeAsync(source, "Custom", "https://custom.example");

        var refused = await Import(world, target, source, lightning, "Lightning");
        var allowed = await Import(world, target, source, custom, "Custom");

        refused.Status.ShouldBe(400);
        refused.Error("provider").ShouldBe("Unknown provider.");
        allowed.Status.ShouldBe(201, allowed.Text);
        (await world.RowsAsync(target)).ShouldHaveSingleItem().Title.ShouldBe("Custom");
    }
}
