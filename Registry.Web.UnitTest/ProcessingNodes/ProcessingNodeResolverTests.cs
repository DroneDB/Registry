using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// Which node an id names for an organization, wherever a task is validated or run: the order of the nodes a caller may use,
/// the ids and which of them wins, the one sentence of a node that cannot be used (unknown, deleted, another organization's,
/// the feature off), the rules of the URL at every resolve, and the token decrypted once per resolve and never kept.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ProcessingNodeResolverTests"
/// </summary>
[TestFixture]
public sealed class ProcessingNodeResolverTests
{
    private const string Token = "lightning-token-0123456789";

    private TestDb<RegistryContext> _db = null!;
    private CountingProtector _protector = null!;

    // A protector that counts what it decrypts
    private sealed class CountingProtector : INodeCredentialProtector
    {
        private readonly NodeCredentialProtector _inner = new(new EphemeralDataProtectionProvider());

        public int Unprotected { get; private set; }

        public string Protect(string plaintext) => _inner.Protect(plaintext);

        public string Unprotect(string ciphertext)
        {
            Unprotected++;
            return _inner.Unprotect(ciphertext);
        }
    }

    [SetUp]
    public void SetUp()
    {
        _db = TestDb.Create<RegistryContext>();
        _protector = new CountingProtector();
        using var db = _db.NewContext();
        db.Organizations.Add(new Organization { Slug = "acme", Name = "Acme", CreationDate = DateTime.UtcNow });
        db.Organizations.Add(new Organization { Slug = "other", Name = "Other", CreationDate = DateTime.UtcNow });
        db.SaveChanges();
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private ProcessingNodeResolver Resolver(Action<ProcessingPlatformSettings>? tweak = null, bool withConfig = true)
    {
        var settings = new ProcessingPlatformSettings
        {
            NodeOdx = withConfig
                ?
                [
                    new NodeOdxNodeConfig { Id = "Default", Url = "http://config-a.local:3000", Title = "Config A" },
                    new NodeOdxNodeConfig { Id = "second", Url = "http://config-b.local:3000", Token = "cfg-secret" }
                ]
                : []
        };
        tweak?.Invoke(settings);
        var options = Microsoft.Extensions.Options.Options.Create(settings);
        return new ProcessingNodeResolver(new NodeOdxNodeRegistry(options), new OrganizationNodeStore(_db.NewContext()),
            new UserNodeCredentialStore(_db.NewContext()), new UserNodeAvailability(options), new NodeUrlPolicy(options), _protector);
    }

    private string AddNode(string org, string title, string url = "https://node.example", string? token = null,
        DateTime? created = null, string? verifyError = null, string? id = null, int version = 3)
    {
        using var db = _db.NewContext();
        var nodeId = id ?? OrganizationNodeStore.NewId();
        db.OrganizationProcessingNodes.Add(new OrganizationProcessingNode
        {
            NodeId = nodeId, OrgSlug = org, Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title),
            Url = url, ProtectedToken = token == null ? null : _protector.Protect(token),
            VerifiedAtUtc = verifyError == null ? DateTime.UtcNow : null, VerifyError = verifyError,
            CreatedBy = "admin", UpdatedBy = "admin", CreatedAtUtc = created ?? DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow, Version = version
        });
        db.SaveChanges();
        return nodeId;
    }

    // ---- The ids ----

    [Test]
    public void ANewId_IsOUnderscoreAnd16LowercaseBase32Characters_AndNeverRepeats()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => OrganizationNodeStore.NewId()).ToList();

        ids.ShouldAllBe(id => System.Text.RegularExpressions.Regex.IsMatch(id, "^o_[a-z2-7]{16}$"));
        ids.Distinct().Count().ShouldBe(ids.Count);
        ids.ShouldAllBe(id => OrganizationNodeStore.IsNodeId(id));
        OrganizationNodeStore.IsNodeId("o_ABCDEFGHABCDEFGH").ShouldBeFalse();
        OrganizationNodeStore.IsNodeId("default").ShouldBeFalse();
    }

    // ---- The order ----

    [Test]
    public async Task TheUsableNodes_AreTheConfiguredOnesInConfigOrder_ThenTheOrganizationsOldestFirstAndById()
    {
        var now = DateTime.UtcNow;
        var late = AddNode("acme", "Late", created: now);
        var tieB = AddNode("acme", "Tie B", created: now.AddHours(-1), id: "o_bbbbbbbbbbbbbbbb");
        var tieA = AddNode("acme", "Tie A", created: now.AddHours(-1), id: "o_aaaaaaaaaaaaaaaa");
        AddNode("other", "Foreign");

        var usable = await Resolver().UsableAsync("acme", CancellationToken.None);

        usable.Select(n => (n.Id, n.Source, n.Title)).ShouldBe(
        [
            ("Default", "config", "Config A"), ("second", "config", "second"),
            (tieA, "org", "Tie A"), (tieB, "org", "Tie B"), (late, "org", "Late")
        ]);
        usable.Where(n => n.Source == "config").ShouldAllBe(n => n.DisplayHost == null);
        usable.Where(n => n.Source == "org").ShouldAllBe(n => n.DisplayHost == "node.example");
    }

    [Test]
    public async Task WhenTheFeatureIsOffForTheCallerOrTheOrganization_OnlyTheConfiguredNodesAreUsable()
    {
        AddNode("acme", "Mine");

        (await Resolver(s => s.AllowUserNodes = false).UsableAsync("acme", CancellationToken.None)).Select(n => n.Id)
            .ShouldBe(["Default", "second"]);
        (await Resolver(s => s.AllowedOrgs = ["other"]).UsableAsync("acme", CancellationToken.None)).Select(n => n.Id)
            .ShouldBe(["Default", "second"]);
        (await Resolver().UsableAsync("acme", CancellationToken.None, userNodesAllowed: false)).Select(n => n.Source)
            .ShouldBe(["config", "config"]);
    }

    // ---- Which id names which node ----

    [Test]
    public async Task AnIdThatNamesAConfiguredNode_WinsOverTheRows_WithoutRegardToCase()
    {
        // A row cannot take the id of a configured node (the ids of rows are made by the server), and the configured node is
        // looked at first whatever the letters
        AddNode("acme", "Mine");

        var node = await Resolver().ResolveAsync("acme", " DEFAULT ", NodeUse.Submit, CancellationToken.None);

        node.Id.ShouldBe("Default");
        node.Source.ShouldBe("config");
        node.Title.ShouldBe("Config A");
        node.DisplayHost.ShouldBeNull();
        node.Version.ShouldBeNull();
        node.Endpoint.Guarded.ShouldBeFalse();
        node.Record.ShouldBe(new TaskNode("Default", "config", "Config A"));
    }

    [Test]
    public async Task AnOrganizationNode_IsDialedThroughTheGuardedClient_AtItsCanonicalUrl_AndNamedByItsHost()
    {
        var id = AddNode("acme", "Studio box", url: "https://10.0.0.7:3000/odx", token: Token);

        var node = await Resolver().ResolveAsync("acme", id, NodeUse.Run, CancellationToken.None);

        node.Source.ShouldBe("org");
        node.DisplayHost.ShouldBe("10.0.0.7:3000");
        node.Version.ShouldBe(3);
        node.Endpoint.ShouldBe(new NodeOdxEndpoint(id, "https://10.0.0.7:3000/odx", Token, "Studio box", Guarded: true));
        node.Record.ShouldBe(new TaskNode(id, "org", "Studio box", "10.0.0.7:3000"));
    }

    [Test]
    public async Task ARequestThatNamesNoNode_RunsOnTheFirstConfiguredNode_NeverOnANodeAUserAdded()
    {
        AddNode("acme", "Mine");
        var resolver = Resolver();

        (await resolver.ResolveAsync("acme", null, NodeUse.Submit, CancellationToken.None)).Id.ShouldBe("Default");
        (await resolver.ResolveAsync("acme", "  ", NodeUse.Run, CancellationToken.None)).Id.ShouldBe("Default");
        resolver.ResolveDefault().Source.ShouldBe("config");
    }

    [Test]
    public async Task WithNoConfiguredNode_ARequestThatNamesNone_IsRefusedAsItAlwaysWas_EvenWhenTheOrganizationHasNodes()
    {
        AddNode("acme", "Mine");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Resolver(withConfig: false).ResolveAsync("acme", null, NodeUse.Submit, CancellationToken.None));

        ex.Message.ShouldBe("No NodeODX processing node is configured.");
    }

    [Test]
    public async Task AnIdThatIsUnknown_Deleted_AnotherOrganizations_OrOfAFeatureThatIsOff_IsOneAndTheSameSentence()
    {
        var foreign = AddNode("other", "Foreign");
        var deleted = AddNode("acme", "Gone");
        using (var db = _db.NewContext())
        {
            db.OrganizationProcessingNodes.Remove(db.OrganizationProcessingNodes.Single(n => n.NodeId == deleted));
            db.SaveChanges();
        }

        var mine = AddNode("acme", "Mine");
        var resolver = Resolver();

        foreach (var id in new[] { "nope", "o_aaaaaaaaaaaaaaaa", foreign, deleted, "O_" + mine[2..].ToUpperInvariant() })
        {
            var ex = await Should.ThrowAsync<NotFoundException>(() =>
                resolver.ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None));
            ex.Message.ShouldBe($"NodeODX node '{id}' is not configured.");
        }

        (await Should.ThrowAsync<NotFoundException>(() => Resolver(s => s.AllowUserNodes = false)
            .ResolveAsync("acme", mine, NodeUse.Submit, CancellationToken.None))).Message
            .ShouldBe($"NodeODX node '{mine}' is not configured.");
        (await Should.ThrowAsync<NotFoundException>(() => Resolver(s => s.AllowedOrgs = ["other"])
            .ResolveAsync("acme", mine, NodeUse.Submit, CancellationToken.None))).Message
            .ShouldBe($"NodeODX node '{mine}' is not configured.");
        (await Should.ThrowAsync<NotFoundException>(() =>
            resolver.ResolveAsync("acme", mine, NodeUse.Submit, CancellationToken.None, userNodesAllowed: false))).Message
            .ShouldBe($"NodeODX node '{mine}' is not configured.");
    }

    [Test]
    public async Task TheOrganizationOnlyResolve_FindsNoConfiguredNode()
    {
        await Should.ThrowAsync<NotFoundException>(() =>
            Resolver().ResolveOrgNodeAsync("acme", "Default", NodeUse.Request, CancellationToken.None));
    }

    // ---- The rules of the URL, at every resolve ----

    [Test]
    public async Task AHostTakenOffTheListAfterTheRowWasSaved_StopsTheRow_AndBringsItBackWhenTheListAllowsItAgain()
    {
        var id = AddNode("acme", "Mine", url: "https://node.example");

        var blocked = await Should.ThrowAsync<BadRequestException>(() => Resolver(s => s.NodeAllowedHosts = ["spark1.webodm.net"])
            .ResolveAsync("acme", id, NodeUse.Request, CancellationToken.None));
        blocked.Message.ShouldBe(NodeSentences.HostBlocked);

        (await Resolver(s => s.NodeAllowedHosts = ["NODE.example"]).ResolveAsync("acme", id, NodeUse.Request,
            CancellationToken.None)).Id.ShouldBe(id);
        (await Resolver().ResolveAsync("acme", id, NodeUse.Request, CancellationToken.None)).Id.ShouldBe(id);
    }

    [Test]
    public async Task AnHttpRowWhileTheKeyIsOff_IsRefusedWithTheHttpsSentence_AndUsableAgainWhenItIsOn()
    {
        var id = AddNode("acme", "Lan box", url: "http://10.0.0.7:3000");

        (await Should.ThrowAsync<BadRequestException>(() =>
            Resolver().ResolveAsync("acme", id, NodeUse.Run, CancellationToken.None))).Message.ShouldBe(NodeSentences.HttpsRequired);
        (await Resolver(s => s.AllowInsecureNodeUrls = true).ResolveAsync("acme", id, NodeUse.Run, CancellationToken.None))
            .Endpoint.Url.ShouldBe("http://10.0.0.7:3000");
    }

    [Test]
    public async Task TheRulesOfTheUrl_DoNotApplyToTheConfiguredNodes()
    {
        var resolver = Resolver(s => s.NodeAllowedHosts = ["spark1.webodm.net"]);

        (await resolver.ResolveAsync("acme", "second", NodeUse.Run, CancellationToken.None)).Endpoint.Url
            .ShouldBe("http://config-b.local:3000");
    }

    // ---- The state of the token ----

    [Test]
    public async Task ANodeWhoseTokenWasRejected_IsRefusedAtSubmitAndAtRun_ButNotWhenItIsLookedAt()
    {
        var id = AddNode("acme", "Lightning", token: Token, verifyError: NodeSentences.TokenRejected);
        var resolver = Resolver();

        foreach (var use in new[] { NodeUse.Submit, NodeUse.Run })
            (await Should.ThrowAsync<BadRequestException>(() => resolver.ResolveAsync("acme", id, use, CancellationToken.None)))
                .Message.ShouldBe("The node rejected the token.");

        // Its options, its status and a test are how a user finds out that it is fixed
        (await resolver.ResolveAsync("acme", id, NodeUse.Request, CancellationToken.None)).Id.ShouldBe(id);
    }

    [Test]
    public async Task AnUnreachableNode_IsNotRefused()
    {
        var id = AddNode("acme", "Down", verifyError: "The node could not be reached: connection refused.");

        (await Resolver().ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None)).Id.ShouldBe(id);
    }

    // ---- The token ----

    [Test]
    public async Task TheTokenIsDecryptedOncePerResolve_ForTheUsesThatDialIt_AndNeverKept()
    {
        var id = AddNode("acme", "Lightning", token: Token);
        var resolver = Resolver();

        (await resolver.ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None)).Endpoint.Token.ShouldBeNull();
        _protector.Unprotected.ShouldBe(0);

        (await resolver.ResolveAsync("acme", id, NodeUse.Run, CancellationToken.None)).Endpoint.Token.ShouldBe(Token);
        _protector.Unprotected.ShouldBe(1);

        (await resolver.ResolveAsync("acme", id, NodeUse.Request, CancellationToken.None)).Endpoint.Token.ShouldBe(Token);
        _protector.Unprotected.ShouldBe(2);
    }

    [Test]
    public async Task ANodeWithoutAToken_DecryptsNothing()
    {
        var id = AddNode("acme", "Open box");

        (await Resolver().ResolveAsync("acme", id, NodeUse.Run, CancellationToken.None)).Endpoint.Token.ShouldBeNull();
        _protector.Unprotected.ShouldBe(0);
    }

    [Test]
    public async Task ANodeEditedAfterItWasResolved_IsTheNextResolvesOwn_NothingIsCached()
    {
        var id = AddNode("acme", "Mine", url: "https://one.example");
        var resolver = Resolver();
        (await resolver.ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None)).Endpoint.Url.ShouldBe("https://one.example");

        using (var db = _db.NewContext())
        {
            var row = db.OrganizationProcessingNodes.Single(n => n.NodeId == id);
            row.Url = "https://two.example";
            row.Version++;
            db.SaveChanges();
        }

        var next = await Resolver().ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None);
        next.Endpoint.Url.ShouldBe("https://two.example");
        next.Version.ShouldBe(4);
        // The same resolver, asked again, reads the database again
        (await resolver.ResolveAsync("acme", id, NodeUse.Submit, CancellationToken.None)).Endpoint.Url.ShouldBe("https://two.example");
    }

    // ---- The node record ----

    [Test]
    public void TheLabelOfARecord_IsTheTitleCutTo100Characters_AndNullWhenBlank()
    {
        TaskNode.FitLabel(new string('x', 140)).ShouldBe(new string('x', 100));
        TaskNode.FitLabel("  Studio box ").ShouldBe("Studio box");
        TaskNode.FitLabel("   ").ShouldBeNull();
        TaskNode.FitLabel(null).ShouldBeNull();
    }
}
