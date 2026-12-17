using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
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
/// The shared-token nodes of the configuration (one URL for everybody, a token of each user's own) in the resolver: where they
/// stand in the order, that they are usable only with the token of the requester and only while the nodes users add are on,
/// what is decrypted and when, the default node that is never one of them, and how a run on one marks the token of the user
/// verified (and not a token the user replaced meanwhile).
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SharedTokenNodeResolverTests"
/// </summary>
[TestFixture]
public sealed class SharedTokenNodeResolverTests
{
    private const string Token = "personal-token-0123456789";
    private const string Alice = "user-alice";
    private const string Bob = "user-bob";

    private TestDb<RegistryContext> _db = null!;
    private Counting _protector = null!;

    private sealed class Counting : INodeCredentialProtector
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
        _protector = new Counting();
        using var db = _db.NewContext();
        db.Organizations.Add(new Organization { Slug = "acme", Name = "Acme", CreationDate = DateTime.UtcNow });
        db.SaveChanges();
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private static ProcessingPlatformSettings Settings(Action<ProcessingPlatformSettings>? tweak = null)
    {
        var settings = new ProcessingPlatformSettings
        {
            NodeOdx =
            [
                new NodeOdxNodeConfig { Id = "Lightning", Url = "https://spark1.webodm.net", Title = "WebODM Lightning", RequiresUserToken = true },
                new NodeOdxNodeConfig { Id = "Default", Url = "http://config-a.local:3000", Title = "Config A" },
                new NodeOdxNodeConfig { Id = "Second", Url = "https://second.example", Title = "Second", RequiresUserToken = true }
            ]
        };
        tweak?.Invoke(settings);
        return settings;
    }

    private ProcessingNodeResolver Resolver(ProcessingPlatformSettings? settings = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(settings ?? Settings());
        return new ProcessingNodeResolver(new NodeOdxNodeRegistry(options), new OrganizationNodeStore(_db.NewContext()),
            new UserNodeCredentialStore(_db.NewContext()), new UserNodeAvailability(options), new NodeUrlPolicy(options), _protector);
    }

    private void AddCredential(string user, string nodeId, string token = Token, string? verifyError = null, int version = 2)
    {
        using var db = _db.NewContext();
        db.UserNodeCredentials.Add(new UserNodeCredential
        {
            UserId = user, ConfigNodeId = nodeId, ProtectedToken = _protector.Protect(token), CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow, VerifiedAtUtc = verifyError == null ? DateTime.UtcNow : null,
            VerifyError = verifyError, Version = version
        });
        db.SaveChanges();
    }

    private string AddOrgNode(string title, string url = "https://org.example")
    {
        using var db = _db.NewContext();
        var id = OrganizationNodeStore.NewId();
        db.OrganizationProcessingNodes.Add(new OrganizationProcessingNode
        {
            NodeId = id, OrgSlug = "acme", Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title), Url = url,
            VerifiedAtUtc = DateTime.UtcNow, CreatedBy = "admin", UpdatedBy = "admin", CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow, Version = 1
        });
        db.SaveChanges();
        return id;
    }

    // ---- The order and the usable set ----

    [Test]
    public async Task TheUsableNodes_AreTheServerTokenOnes_ThenTheSharedOnesTheRequesterHasATokenFor_ThenTheOrganizationsOwn()
    {
        AddCredential(Alice, "Second");
        AddCredential(Alice, "Lightning");
        AddCredential(Bob, "Lightning");
        var org = AddOrgNode("Studio box", "https://studio.example");

        var usable = await Resolver().UsableAsync("acme", CancellationToken.None, requesterId: Alice);

        usable.Select(n => (n.Id, n.Source, n.Title, n.DisplayHost)).ShouldBe(
        [
            ("Default", "config", "Config A", null),
            ("Lightning", "shared", "WebODM Lightning", null),
            ("Second", "shared", "Second", null),
            (org, "org", "Studio box", "studio.example")
        ]);
    }

    [Test]
    public async Task ASharedNode_IsNotUsable_WithoutATokenOfTheRequester_ForAnonymousWork_OrWhileTheNodesUsersAddAreOff()
    {
        AddCredential(Alice, "Lightning");

        (await Resolver().UsableAsync("acme", CancellationToken.None, requesterId: Bob)).Select(n => n.Id).ShouldBe(["Default"]);
        (await Resolver().UsableAsync("acme", CancellationToken.None, requesterId: null)).Select(n => n.Id).ShouldBe(["Default"]);
        (await Resolver().UsableAsync("acme", CancellationToken.None, userNodesAllowed: false, requesterId: Alice))
            .Select(n => n.Id).ShouldBe(["Default"]);
        (await Resolver(Settings(s => s.AllowUserNodes = false)).UsableAsync("acme", CancellationToken.None, requesterId: Alice))
            .Select(n => n.Id).ShouldBe(["Default"]);
        (await Resolver(Settings(s => s.AllowedOrgs = ["other"])).UsableAsync("acme", CancellationToken.None, requesterId: Alice))
            .Select(n => n.Id).ShouldBe(["Default"]);
    }

    [Test]
    public void TheDefaultNode_IsTheFirstServerTokenOne_NeverASharedOne_EvenWhenItComesFirst()
    {
        var resolved = Resolver().ResolveDefault();

        resolved.Id.ShouldBe("Default");
        resolved.Source.ShouldBe("config");
    }

    [Test]
    public void WithOnlySharedNodesConfigured_NoNodeIsTheDefault()
    {
        var settings = Settings(s => s.NodeOdx = [s.NodeOdx[0]]);

        var ex = Should.Throw<InvalidOperationException>(() => Resolver(settings).ResolveDefault());

        ex.Message.ShouldBe(NodeSentences.NoneConfigured);
    }

    // ---- Resolving ----

    [Test]
    public async Task ASharedNode_IsResolvedWithTheRequestersToken_AsTheConfigurationSpellsItsId_OnlyAsFarAsTheUseNeeds()
    {
        AddCredential(Alice, "Lightning", version: 5);
        AddCredential(Bob, "Lightning", token: "token-of-bob");

        var submit = await Resolver().ResolveAsync("acme", "lightning", NodeUse.Submit, CancellationToken.None, requesterId: Alice);
        var unprotectedAfterSubmit = _protector.Unprotected;
        var run = await Resolver().ResolveAsync("acme", "LIGHTNING", NodeUse.Run, CancellationToken.None, requesterId: Alice);
        var request = await Resolver().ResolveAsync("acme", "Lightning", NodeUse.Request, CancellationToken.None, requesterId: Bob);

        unprotectedAfterSubmit.ShouldBe(0, "a submit only checks");
        submit.Id.ShouldBe("Lightning");
        submit.Source.ShouldBe(NodeSources.Shared);
        submit.Title.ShouldBe("WebODM Lightning");
        submit.DisplayHost.ShouldBeNull();
        submit.Endpoint.Token.ShouldBeNull();
        submit.Endpoint.Guarded.ShouldBeTrue();
        submit.Endpoint.Url.ShouldBe("https://spark1.webodm.net");
        submit.Version.ShouldBe(5);
        submit.Record.ShouldBe(new TaskNode("Lightning", "shared", "WebODM Lightning"));
        run.Endpoint.Token.ShouldBe(Token);
        request.Endpoint.Token.ShouldBe("token-of-bob");
        _protector.Unprotected.ShouldBe(2, "one decryption for each resolve that needed the token");
    }

    [Test]
    public async Task WithoutATokenOfTheRequester_TheNodeNeedsOne_WhoeverElseHasStoredOne()
    {
        AddCredential(Alice, "Lightning");

        foreach (var requester in new string?[] { Bob, null })
        foreach (var use in Enum.GetValues<NodeUse>())
        {
            var ex = await Should.ThrowAsync<BadRequestException>(() =>
                Resolver().ResolveAsync("acme", "Lightning", use, CancellationToken.None, requesterId: requester));
            ex.Message.ShouldBe("Add your token for WebODM Lightning to use this node.");
        }

        _protector.Unprotected.ShouldBe(0);
    }

    [Test]
    public async Task ATokenTheNodeRejected_IsRefusedAtSubmitAndRun_WithoutDecrypting_ButStillServesTheRequestsThatLookAtTheNode()
    {
        AddCredential(Alice, "Lightning", verifyError: NodeSentences.TokenRejected);

        foreach (var use in new[] { NodeUse.Submit, NodeUse.Run })
            (await Should.ThrowAsync<BadRequestException>(() =>
                Resolver().ResolveAsync("acme", "Lightning", use, CancellationToken.None, requesterId: Alice)))
                .Message.ShouldBe(NodeSentences.TokenRejected);
        _protector.Unprotected.ShouldBe(0);

        var request = await Resolver().ResolveAsync("acme", "Lightning", NodeUse.Request, CancellationToken.None, requesterId: Alice);
        request.Endpoint.Token.ShouldBe(Token);
    }

    [Test]
    public async Task AnUnreachableToken_IsUsable()
    {
        AddCredential(Alice, "Lightning", verifyError: "The node could not be reached: timed out after 30 s.");

        var run = await Resolver().ResolveAsync("acme", "Lightning", NodeUse.Run, CancellationToken.None, requesterId: Alice);

        run.Endpoint.Token.ShouldBe(Token);
    }

    [Test]
    public async Task WhileTheNodesUsersAddAreOff_ASharedNodeIsAsUnknownAsAnyId_WithTheIdAsTyped()
    {
        AddCredential(Alice, "Lightning");
        var cases = new (ProcessingNodeResolver Resolver, bool Allowed)[]
        {
            (Resolver(), false),
            (Resolver(Settings(s => s.AllowUserNodes = false)), true),
            (Resolver(Settings(s => s.AllowedOrgs = ["other"])), true)
        };

        foreach (var (resolver, allowed) in cases)
        {
            var ex = await Should.ThrowAsync<NotFoundException>(() =>
                resolver.ResolveAsync("acme", "lightning", NodeUse.Submit, CancellationToken.None, allowed, Alice));
            ex.Message.ShouldBe("NodeODX node 'lightning' is not configured.");
        }
    }

    [Test]
    public async Task TheOrganizationRoutesOwnLookup_NeverFindsASharedNode()
    {
        AddCredential(Alice, "Lightning");

        var ex = await Should.ThrowAsync<NotFoundException>(() =>
            Resolver().ResolveOrgNodeAsync("acme", "Lightning", NodeUse.Request, CancellationToken.None));

        ex.Message.ShouldBe("NodeODX node 'Lightning' is not configured.");
    }

    [Test]
    public async Task AServerTokenNode_IsResolvedAsBefore_WithoutARequester()
    {
        var resolved = await Resolver().ResolveAsync("acme", "default", NodeUse.Run, CancellationToken.None);

        resolved.Source.ShouldBe(NodeSources.Config);
        resolved.Endpoint.Guarded.ShouldBeFalse();
        resolved.Version.ShouldBeNull();
    }

    // ---- The registry views ----

    [Test]
    public void TheRegistry_KeepsAllConfiguredNodes_AndTellsTheTwoKindsApart_InConfiguredOrder()
    {
        var registry = new NodeOdxNodeRegistry(Microsoft.Extensions.Options.Options.Create(Settings()));

        registry.All.Select(n => n.Id).ShouldBe(["Lightning", "Default", "Second"]);
        registry.ServerTokenNodes.Select(n => n.Id).ShouldBe(["Default"]);
        registry.SharedTokenNodes.Select(n => n.Id).ShouldBe(["Lightning", "Second"]);
        registry.ResolveServerToken("lightning").ShouldBeNull();
        registry.ResolveServerToken("DEFAULT")!.Id.ShouldBe("Default");
        registry.ResolveShared("second")!.Id.ShouldBe("Second");
        registry.ResolveShared("default").ShouldBeNull();
        registry.ResolveShared(null).ShouldBeNull();
        registry.ResolveServerToken("  ").ShouldBeNull();
        registry.SharedTokenNodes.ShouldAllBe(n => n.Token == null && n.Guarded);
    }

    // ---- A run that completes ----

    [Test]
    public async Task ACompletedRunOnASharedNode_VerifiesTheRequestersToken_UnlessTheyReplacedItMeanwhile()
    {
        AddCredential(Alice, "Lightning", verifyError: "The node could not be reached: timed out after 30 s.", version: 1);
        var run = await Resolver().ResolveAsync("acme", "Lightning", NodeUse.Run, CancellationToken.None, requesterId: Alice);
        var writer = new NodeVerificationWriter(new OrganizationNodeStore(_db.NewContext()), new UserNodeCredentialStore(_db.NewContext()));

        (await writer.CompletedAsync("acme", Alice, run, CancellationToken.None)).ShouldBeTrue();
        var row = StoredCredential(Alice);
        row.VerifiedAtUtc.ShouldNotBeNull();
        row.VerifyError.ShouldBeNull();
        row.Version.ShouldBe(1, "a verification does not change the version");

        // The user saves a token that the node rejects while the run goes on: the run does not vouch for the new one
        using (var db = _db.NewContext())
        {
            var stored = db.UserNodeCredentials.Single(c => c.UserId == Alice);
            stored.Version = 2;
            stored.VerifiedAtUtc = null;
            stored.VerifyError = NodeSentences.TokenRejected;
            db.SaveChanges();
        }

        (await writer.CompletedAsync("acme", Alice, run, CancellationToken.None)).ShouldBeFalse();
        StoredCredential(Alice).VerifyError.ShouldBe(NodeSentences.TokenRejected);
    }

    [Test]
    public async Task ACompletedRun_NeverMarksAnotherUsersToken_NorAServerTokenNodesNonexistentRow()
    {
        AddCredential(Alice, "Lightning", verifyError: NodeSentences.TokenRejected, version: 1);
        AddCredential(Bob, "Lightning", verifyError: NodeSentences.TokenRejected, version: 1);
        var run = await Resolver().ResolveAsync("acme", "Lightning", NodeUse.Request, CancellationToken.None, requesterId: Alice);
        var config = await Resolver().ResolveAsync("acme", "Default", NodeUse.Run, CancellationToken.None);
        var writer = new NodeVerificationWriter(new OrganizationNodeStore(_db.NewContext()), new UserNodeCredentialStore(_db.NewContext()));

        (await writer.CompletedAsync("acme", Alice, run, CancellationToken.None)).ShouldBeTrue();
        (await writer.CompletedAsync("acme", null, run, CancellationToken.None)).ShouldBeFalse();
        (await writer.CompletedAsync("acme", Alice, config, CancellationToken.None)).ShouldBeFalse();

        StoredCredential(Alice).VerifiedAtUtc.ShouldNotBeNull();
        StoredCredential(Bob).VerifiedAtUtc.ShouldBeNull();
    }

    [Test]
    public async Task ACompletedRunOnAnOrganizationNode_StillVerifiesTheNode()
    {
        var id = AddOrgNode("Studio box");
        using (var db = _db.NewContext())
        {
            var row = db.OrganizationProcessingNodes.Single(n => n.NodeId == id);
            row.VerifiedAtUtc = null;
            row.VerifyError = NodeSentences.TokenRejected;
            db.SaveChanges();
        }

        var run = await Resolver().ResolveAsync("acme", id, NodeUse.Request, CancellationToken.None);
        var writer = new NodeVerificationWriter(new OrganizationNodeStore(_db.NewContext()), new UserNodeCredentialStore(_db.NewContext()));

        (await writer.CompletedAsync("acme", Alice, run, CancellationToken.None)).ShouldBeTrue();

        using var check = _db.NewContext();
        check.OrganizationProcessingNodes.Single(n => n.NodeId == id).VerifiedAtUtc.ShouldNotBeNull();
    }

    private UserNodeCredential StoredCredential(string user)
    {
        using var db = _db.NewContext();
        return db.UserNodeCredentials.AsNoTracking().Single(c => c.UserId == user && c.ConfigNodeId == "Lightning");
    }
}
