using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The presets an organization administrator adds a node from, through HTTP on the real host: the list, a node made from a
/// preset whose address is locked (the Hub's address wins over the one sent in a create and in a move to the preset, another
/// address sent for a node of the preset is refused unless the same update makes it custom, and moving a node to the preset
/// is a change of address that probes when the address differs), the host list that still applies, and the switch that
/// hides the built-in presets for new nodes while the ones already stored keep working.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodePresetsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class NodePresetsHttpTests
{
    private const string P = "AppSettings:ProcessingPlatform:";
    private const string Lightning = "webodm-lightning";
    private const string LightningHost = "spark1.webodm.net";
    private const string Token = "tkn-lightning-secret";

    private NodeWorld _world = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _world = await StartAsync();

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    [SetUp]
    public void SetUp()
    {
        _world.Answer(LightningHost, _ => Verified);
        _world.Time.Advance(TimeSpan.FromSeconds(60));
    }

    private async Task<Reply> Post(string org, string json, string user = OrgAdmin)
    {
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        return await _world.SendAsync(HttpMethod.Post, Route(org), user, json);
    }

    private async Task<Reply> Put(string org, string id, string json)
    {
        _world.Time.Advance(TimeSpan.FromSeconds(11));
        return await _world.SendAsync(HttpMethod.Put, Route(org, id), OrgAdmin, json);
    }

    // ---- The list ----

    [Test]
    public async Task TheList_HasTheLightningPreset_WithItsLockedAddress_ForAnySignedInUser()
    {
        foreach (var user in new[] { Writer, Reader, Outsider, InstanceAdmin })
        {
            var reply = await _world.GetAsync("/sys/processingNodes/presets", user);

            reply.Status.ShouldBe(200, $"{user}: {reply.Text}");
            var preset = reply.Json.AsArray().ShouldHaveSingleItem()!;
            preset["id"]!.GetValue<string>().ShouldBe(Lightning);
            preset["title"]!.GetValue<string>().ShouldBe("WebODM Lightning");
            preset["url"]!.GetValue<string>().ShouldBe("https://spark1.webodm.net");
            preset["lockUrl"]!.GetValue<bool>().ShouldBeTrue();
            preset["tokenHelpUrl"]!.GetValue<string>().ShouldBe("https://webodm.net/register?utm_source=dronedb-hub&utm_medium=referral&utm_campaign=webodm-lightning");
        }
    }

    [Test]
    public async Task APreset_IsNeverARowOfAPicker_NotOfTheOperatorsList_NorOfAnOrganization()
    {
        var org = await _world.NewOrganizationAsync();

        (await _world.GetAsync("/sys/processingNodes", Writer)).Json.AsArray()
            .Select(n => n!["id"]!.GetValue<string>()).ShouldBe(["cfg"]);
        (await _world.GetAsync(Route(org), Writer)).Json.AsArray().ShouldBeEmpty();
    }

    // ---- A node made from the preset ----

    [Test]
    public async Task ACreate_WithTheLockedPreset_StoresThePresetsAddress_WhateverAddressWasSent_AndProbesIt()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await Post(org, $$"""{"title":"Our Lightning","url":"https://evil.example/steal","provider":"{{Lightning}}","token":"{{Token}}"}""");

        reply.Status.ShouldBe(201, reply.Text);
        reply.Json["provider"]!.GetValue<string>().ShouldBe(Lightning);
        reply.Json["displayHost"]!.GetValue<string>().ShouldBe(LightningHost);
        var row = (await _world.RowsAsync(org)).ShouldHaveSingleItem();
        row.Url.ShouldBe("https://spark1.webodm.net");
        row.Provider.ShouldBe(Lightning);
        _world.LastProbe.Url.ShouldBe("https://spark1.webodm.net");
        _world.LastProbe.Token.ShouldBe(Token);
        _world.Probed.ShouldNotContain(p => p.Url.Contains("evil"));
    }

    [Test]
    public async Task ACreate_WithThePresetAndNoAddress_Works_AndTheProviderIsStoredAsThePresetSpellsIt()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await Post(org, """{"title":"Lightning","provider":" WebODM-Lightning "}""");

        reply.Status.ShouldBe(201, reply.Text);
        (await _world.RowsAsync(org)).Single().Provider.ShouldBe(Lightning);
    }

    [Test]
    public async Task AnUnknownProvider_IsRefusedUnderTheProviderField_AndNothingIsStored()
    {
        var org = await _world.NewOrganizationAsync();

        var reply = await Post(org, """{"title":"X","url":"https://node.example","provider":"nope"}""");

        reply.Status.ShouldBe(400);
        reply.Error("provider").ShouldBe("Unknown provider.");
        (await _world.RowsAsync(org)).ShouldBeEmpty();
    }

    [Test]
    public async Task APresetOfALockedAddress_StillFollowsTheHostList()
    {
        using var world = await StartAsync(new Dictionary<string, string> { [P + "NodeAllowedHosts:0"] = "elsewhere.example" });
        var org = await world.NewOrganizationAsync();

        var reply = await world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"L","provider":"{{Lightning}}"}""");

        reply.Status.ShouldBe(400);
        reply.Error("url").ShouldBe(NodeSentences.HostBlocked);
        (await world.RowsAsync(org)).ShouldBeEmpty();
    }

    // ---- Update ----

    [Test]
    public async Task ChangingACustomNodeToThePreset_SetsThePresetsAddress_AndProbesBecauseTheAddressDiffers()
    {
        var org = await _world.NewOrganizationAsync();
        var host = _world.NewHost();
        var id = (await _world.CreateAsync(org, "Custom", host)).Json["nodeId"]!.GetValue<string>();
        var probes = _world.Probed.Count;

        var reply = await Put(org, id, $$"""{"version":1,"provider":"{{Lightning}}","url":"https://ignored.example"}""");

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["provider"]!.GetValue<string>().ShouldBe(Lightning);
        reply.Json["displayHost"]!.GetValue<string>().ShouldBe(LightningHost);
        reply.Json["version"]!.GetValue<int>().ShouldBe(2);
        (await _world.RowAsync(org, id))!.Url.ShouldBe("https://spark1.webodm.net");
        _world.Probed.Count.ShouldBe(probes + 1);
        _world.LastProbe.Url.ShouldBe("https://spark1.webodm.net");
    }

    [Test]
    public async Task ChangingToThePresetWhenTheNodeAlreadyHasItsAddress_IsNoChangeOfAddress_SoItDoesNotProbe()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await _world.CreateAsync(org, "Already there", LightningHost)).Json["nodeId"]!.GetValue<string>();
        var probes = _world.Probed.Count;

        var reply = await Put(org, id, $$"""{"version":1,"provider":"{{Lightning}}"}""");

        reply.Status.ShouldBe(200, reply.Text);
        reply.Json["provider"]!.GetValue<string>().ShouldBe(Lightning);
        _world.Probed.Count.ShouldBe(probes);
    }

    [Test]
    public async Task AnotherAddressForANodeOfThePreset_IsRefusedUnderTheUrlField_AndChangesNothing()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await Post(org, $$"""{"title":"Lightning","provider":"{{Lightning}}"}""")).Json["nodeId"]!.GetValue<string>();
        var probes = _world.Probed.Count;

        var moved = await Put(org, id, """{"version":1,"url":"https://evil.example"}""");
        var named = await Put(org, id, $$"""{"version":1,"provider":"{{Lightning}}","title":"Moved","url":"https://evil.example"}""");
        var renamed = await Put(org, id, """{"version":1,"title":"Lightning (studio)"}""");

        moved.Status.ShouldBe(400, moved.Text);
        moved.Error("url").ShouldBe(NodeSentences.LockedAddress("WebODM Lightning"));
        named.Status.ShouldBe(400, named.Text);
        named.Error("url").ShouldBe(NodeSentences.LockedAddress("WebODM Lightning"));
        renamed.Status.ShouldBe(200, renamed.Text);
        renamed.Json["version"]!.GetValue<int>().ShouldBe(2, "the refused updates wrote nothing");
        var row = (await _world.RowAsync(org, id))!;
        row.Url.ShouldBe("https://spark1.webodm.net");
        row.Title.ShouldBe("Lightning (studio)");
        _world.Probed.Count.ShouldBe(probes, "the address did not change, and an edit that leaves it and the token as they are never probes");
    }

    [Test]
    public async Task ThePresetsOwnAddress_SentForANodeOfThePreset_ChangesNothing_AndDoesNotProbe()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await Post(org, $$"""{"title":"Lightning","provider":"{{Lightning}}"}""")).Json["nodeId"]!.GetValue<string>();
        var probes = _world.Probed.Count;

        var same = await Put(org, id, """{"version":1,"url":"HTTPS://Spark1.WebODM.net/"}""");

        same.Status.ShouldBe(200, same.Text);
        same.Json["provider"]!.GetValue<string>().ShouldBe(Lightning);
        (await _world.RowAsync(org, id))!.Url.ShouldBe("https://spark1.webodm.net");
        _world.Probed.Count.ShouldBe(probes);
    }

    [Test]
    public async Task AnAddressSentWithTheNodeMadeCustom_MovesTheNodeOfThePreset_InOneUpdate()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await Post(org, $$"""{"title":"Lightning","provider":"{{Lightning}}"}""")).Json["nodeId"]!.GetValue<string>();
        var other = _world.NewHost();

        var moved = await Put(org, id, $$"""{"version":1,"provider":"","url":"https://{{other}}"}""");

        moved.Status.ShouldBe(200, moved.Text);
        moved.Json["provider"].ShouldBeNull();
        moved.Json["displayHost"]!.GetValue<string>().ShouldBe(other);
        (await _world.RowAsync(org, id))!.Url.ShouldBe($"https://{other}");
        _world.LastProbe.Url.ShouldBe($"https://{other}");
    }

    [Test]
    public async Task MakingAPresetNodeCustom_KeepsItsAddress_AndAnAddressSentWithItMovesTheNode()
    {
        var org = await _world.NewOrganizationAsync();
        var id = (await Post(org, $$"""{"title":"Lightning","provider":"{{Lightning}}"}""")).Json["nodeId"]!.GetValue<string>();
        var other = _world.NewHost();

        var custom = await Put(org, id, """{"version":1,"provider":""}""");
        var moved = await Put(org, id, $$"""{"version":2,"url":"https://{{other}}"}""");

        custom.Json["provider"].ShouldBeNull();
        (await _world.RowAsync(org, id))!.Url.ShouldBe($"https://{other}");
        moved.Status.ShouldBe(200, moved.Text);
    }

    // ---- DisableBuiltInPresets ----

    [Test]
    public async Task WithThePresetsDisabled_TheListIsEmpty_AndANewNodeThatNamesOneIsRefused_ACustomNodeStillWorks()
    {
        using var world = await StartAsync(new Dictionary<string, string> { [P + "DisableBuiltInPresets"] = "true" });
        world.Answer(LightningHost, _ => Verified);
        var org = await world.NewOrganizationAsync();

        var list = await world.GetAsync("/sys/processingNodes/presets", Writer);
        var refused = await world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, $$"""{"title":"L","provider":"{{Lightning}}"}""");
        var custom = await world.SendAsync(HttpMethod.Post, Route(org), OrgAdmin, """{"title":"L","url":"https://spark1.webodm.net"}""");

        list.Status.ShouldBe(200);
        list.Json.AsArray().ShouldBeEmpty();
        refused.Status.ShouldBe(400);
        refused.Error("provider").ShouldBe("Unknown provider.");
        custom.Status.ShouldBe(201, custom.Text);
        custom.Json["provider"].ShouldBeNull();
    }

    [Test]
    public async Task WithThePresetsDisabled_ACustomNodeIsNotMovedToAPreset_AndANodeAlreadyOfOneKeepsWorking()
    {
        using var world = await StartAsync(new Dictionary<string, string> { [P + "DisableBuiltInPresets"] = "true" });
        world.Answer(LightningHost, _ => Verified);
        var org = await world.NewOrganizationAsync();
        var custom = (await world.CreateAsync(org, "Custom", world.NewHost())).Json["nodeId"]!.GetValue<string>();
        // A node made from the preset before the switch was turned on
        string existing;
        using (var scope = world.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            existing = OrganizationNodeStore.NewId();
            db.OrganizationProcessingNodes.Add(new OrganizationProcessingNode
            {
                NodeId = existing, OrgSlug = org, Title = "Lightning", TitleKey = "lightning", Url = "https://spark1.webodm.net",
                Provider = Lightning, VerifiedAtUtc = DateTime.UtcNow, CreatedBy = "seed", UpdatedBy = "seed",
                CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, Version = 1
            });
            await db.SaveChangesAsync();
        }

        var moved = await world.SendAsync(HttpMethod.Put, Route(org, custom), OrgAdmin, $$"""{"version":1,"provider":"{{Lightning}}"}""");
        var renamed = await world.SendAsync(HttpMethod.Put, Route(org, existing), OrgAdmin, """{"version":1,"title":"Lightning (studio)"}""");
        var same = await world.SendAsync(HttpMethod.Put, Route(org, existing), OrgAdmin, $$"""{"version":2,"provider":"{{Lightning}}"}""");
        // The preset is no longer offered, and the address of a node of it is still its own
        var addressed = await world.SendAsync(HttpMethod.Put, Route(org, existing), OrgAdmin, """{"version":3,"url":"https://evil.example"}""");
        world.Time.Advance(TimeSpan.FromSeconds(11));
        var tested = await world.SendAsync(HttpMethod.Post, Route(org, existing + "/test"), Writer);

        moved.Status.ShouldBe(400);
        moved.Error("provider").ShouldBe("Unknown provider.");
        renamed.Status.ShouldBe(200, renamed.Text);
        same.Status.ShouldBe(200, same.Text);
        addressed.Status.ShouldBe(400, addressed.Text);
        addressed.Error("url").ShouldBe(NodeSentences.LockedAddress("WebODM Lightning"));
        tested.Status.ShouldBe(200);
        tested.Json["verified"]!.GetValue<bool>().ShouldBeTrue();
        (await world.RowAsync(org, existing))!.Provider.ShouldBe(Lightning);
        (await world.GetAsync(Route(org), Writer)).Json.AsArray().Count.ShouldBe(2);
    }

    [Test]
    public async Task WithTheSwitchOff_ThePresetRouteIsForbidden_NotAnEmptyList()
    {
        using var world = await StartAsync(new Dictionary<string, string> { [P + "AllowUserNodes"] = "false" });

        (await world.GetAsync("/sys/processingNodes/presets", Writer)).Status.ShouldBe(403);
    }
}
