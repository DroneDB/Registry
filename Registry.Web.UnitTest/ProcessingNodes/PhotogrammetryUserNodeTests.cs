using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire.InMemory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Adapters.Archives;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Processing;
using Registry.Web.Test.Support;
using Shouldly;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The photogrammetry task and the nodes users add: the node a submit settles (written into the stored parameters before the
/// request is hashed, and into the task's record when the task is queued), what a submit refuses without dialing anything,
/// the node a retry and a queued request of before the upgrade run on, and the worker that resolves the node once, at the
/// start of the job, and marks the node verified when the run completes (unless the node was changed meanwhile).
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PhotogrammetryUserNodeTests"
/// </summary>
[TestFixture]
public sealed class PhotogrammetryUserNodeTests
{
    private const string Org = "acme";
    private const string Ds = "survey";
    private const string Token = "tkn-lightning-secret";

    private string _dir = null!;
    private TestDb<RegistryContext> _db = null!;
    private Mock<INodeOdxClient> _node = null!;
    private Mock<IJobIndexQuery> _index = null!;
    private Mock<IBackgroundJobsProcessor> _processor = null!;
    private List<(IndexPayload Payload, string RequestJson)> _enqueued = null!;
    private InMemoryStorage _storage = null!;
    private CountingProtector _protector = null!;

    private sealed class CountingProtector : INodeCredentialProtector
    {
        private readonly NodeCredentialProtector _inner =
            new(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());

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
        _dir = Path.Combine(Path.GetTempPath(), "ddb_usernode_" + Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Combine(_dir, "source"));
        _db = TestDb.Create<RegistryContext>();
        using (var seed = _db.NewContext())
        {
            seed.Organizations.Add(new Organization { Slug = Org, Name = "Acme", CreationDate = DateTime.UtcNow });
            seed.Organizations.Add(new Organization { Slug = "other", Name = "Other", CreationDate = DateTime.UtcNow });
            seed.SaveChanges();
        }

        _imageCount = 2;
        _files = [];
        _protector = new CountingProtector();
        _node = new Mock<INodeOdxClient>();
        _storage = new InMemoryStorage();
        _enqueued = [];
        _index = new Mock<IJobIndexQuery>();
        _index.Setup(q => q.GetActiveOutputsAsync(Org, Ds, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _processor = new Mock<IBackgroundJobsProcessor>();
        _processor
            .Setup(p => p.EnqueueIndexed(It.IsAny<Expression<Func<HeavyTaskJobWrapper, Task>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Func<HeavyTaskJobWrapper, Task>>, IndexPayload>((call, payload) =>
                _enqueued.Add((payload, (string)Expression.Lambda(((MethodCallExpression)call.Body).Arguments[2]).Compile().DynamicInvoke()!)))
            .Returns(() => "task-" + _enqueued.Count);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        _storage.Dispose();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    // ---- The harness ----

    private static ProcessingPlatformSettings Settings(Action<ProcessingPlatformSettings>? tweak = null, bool withConfig = true)
    {
        var settings = new ProcessingPlatformSettings
        {
            NodeOdx = withConfig
                ? [new NodeOdxNodeConfig { Id = "Default", Url = "http://config-a.local:3000", Title = "Config A" }]
                : []
        };
        tweak?.Invoke(settings);
        return settings;
    }

    private ServiceProvider Services(ProcessingPlatformSettings settings)
    {
        var platform = MsOptions.Create(settings);
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddNodeResolution(platform);
        services.RemoveAll<INodeCredentialProtector>();
        services.AddSingleton<INodeCredentialProtector>(_protector);
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private PhotogrammetryTool Tool(ProcessingPlatformSettings settings)
    {
        var provider = Services(settings);
        var platform = MsOptions.Create(settings);
        var appSettings = new AppSettings { ProcessingPlatform = settings };
        var runner = new NodeOdxTaskRunner(_node.Object, TestScratch.For(Path.Combine(_dir, "scratch")), platform);
        var results = new PhotogrammetryResultsImport(TestArchives.Extractor(new SharpCompressArchiveExtractor()),
            TestJobs.FileIndexer(), TestSettings.Options<ImportSettings>(MsOptions.Create(appSettings)), platform,
            new Registry.Adapters.FileSystem());
        return new PhotogrammetryTool(runner, results, provider.GetRequiredService<IServiceScopeFactory>(), TestPaths.Policy,
            TestPhotogrammetry.Sources);
    }

    // How many images the dataset has: two, unless a test of the cap on images says otherwise
    private int _imageCount = 2;

    // The entries of the dataset a selection is resolved over (paths); a path ending in .jpg is an image
    private string[] _files = [];

    private Mock<IDDB> SourceDdb(string folder)
    {
        var source = new Mock<IDDB>();
        source.SetupGet(d => d.DatasetFolderPath).Returns(Path.Combine(folder, "source"));
        var images = Enumerable.Range(0, _imageCount).Select(i => $"img{i}.jpg")
            .Select(p => new Registry.Ports.DroneDB.Entry { Path = p, Type = EntryType.Image, Size = 100 }).ToList();
        source.Setup(d => d.Find(It.IsAny<EntryQuery>())).Returns(images);
        TestPhotogrammetry.WriteFiles(Path.Combine(folder, "source"), images.Select(e => e.Path));
        source.Setup(d => d.GetLocalPath(It.IsAny<string>())).Returns<string>(p => Path.Combine(folder, "source", p));
        source.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>())).Returns([
            .. _files.Select(p => new EntrySummary
                { Path = p, Type = p.EndsWith(".jpg", StringComparison.Ordinal) ? EntryType.Image : EntryType.Generic, Size = 100 })
        ]);
        TestPhotogrammetry.WriteFiles(Path.Combine(folder, "source"), _files);
        // The results of a run are indexed as they are written
        source.Setup(d => d.AddRawBatch(It.IsAny<IReadOnlyList<string>>())).Returns([]);
        return source;
    }

    private HeavyTaskRunner Runner(PhotogrammetryTool tool, ProcessingPlatformSettings settings, bool rolesAllowed = true)
    {
        var registry = new Mock<IHeavyToolRegistry>();
        registry.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<string?>())).Returns(tool);
        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        var datasets = new Mock<IDatasetResolver>();
        datasets.Setup(d => d.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dataset);
        var ddbManager = new Mock<IDdbManager>();
        ddbManager.Setup(m => m.Get(Org, dataset.InternalRef)).Returns(SourceDdb(_dir).Object);

        var options = TestSettings.Options<ProcessingPlatformSettings>(
            MsOptions.Create(new AppSettings { ProcessingPlatform = settings }));
        // The roles of the caller: the one test that narrows them says that the caller is no administrator
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.IsUserAdmin()).ReturnsAsync(rolesAllowed);
        var admission = new HeavyTaskAdmissionChecks(new HeavyTaskDedup(_index.Object, options), _index.Object,
            Mock.Of<IStorageQuota>(), new HeavyTaskQuota(_index.Object, options),
            new UserNodeAccess(new UserNodeAvailability(options), options, auth.Object),
            NullLogger<HeavyTaskAdmissionChecks>.Instance);
        return new HeavyTaskRunner(registry.Object, datasets.Object, ddbManager.Object, admission,
            new HeavyTaskSubmitLock(_storage), _processor.Object, NullLogger<HeavyTaskRunner>.Instance);
    }

    private static HeavyTaskSubmitRequest Submit(object parameters, string? user = "writer", bool withCaller = true) =>
        new(Org, Ds, "photogrammetry", null, null, JsonSerializer.SerializeToElement(parameters), false, user,
            withCaller ? new ClaimsPrincipal(new ClaimsIdentity("test")) : null);

    private string AddNode(string title, string url = "https://node.example", string? token = null, string org = Org,
        string? verifyError = null, DateTime? created = null, int version = 1)
    {
        using var db = _db.NewContext();
        var id = OrganizationNodeStore.NewId();
        db.OrganizationProcessingNodes.Add(new OrganizationProcessingNode
        {
            NodeId = id, OrgSlug = org, Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title), Url = url,
            ProtectedToken = token == null ? null : _protector.Protect(token),
            VerifiedAtUtc = verifyError == null ? DateTime.UtcNow : null, VerifyError = verifyError,
            CreatedBy = "admin", UpdatedBy = "admin", CreatedAtUtc = created ?? DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow, Version = version
        });
        db.SaveChanges();
        return id;
    }

    private OrganizationProcessingNode Row(string id)
    {
        using var db = _db.NewContext();
        return db.OrganizationProcessingNodes.AsNoTracking().Single(n => n.NodeId == id);
    }

    private static string NodeIdOf(string requestJson) =>
        JsonSerializer.Deserialize<HeavyToolRequest>(requestJson)!.Params.GetProperty("nodeId").GetString()!;

    // ---- Submit: the node is settled, stored with the task and recorded ----

    [Test]
    public async Task ASubmitThatNamesAnOrganizationNode_StoresItsIdInTheParameters_AndItsRecordInTheTaskWhenItIsQueued()
    {
        var settings = Settings();
        var id = AddNode("Studio box", "https://10.0.0.7:3000/odx", Token);

        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results", name = "run" }));

        var (payload, requestJson) = _enqueued.ShouldHaveSingleItem();
        payload.Node.ShouldBe(new TaskNode(id, "org", "Studio box", "10.0.0.7:3000"));
        var stored = JsonSerializer.Deserialize<HeavyToolRequest>(requestJson)!;
        stored.Params.GetProperty("nodeId").GetString().ShouldBe(id);
        stored.Params.GetProperty("destPath").GetString().ShouldBe("results");
        stored.Params.GetProperty("name").GetString().ShouldBe("run");
        // Nothing is dialed, and no token is read: a submit only checks
        _node.Invocations.ShouldBeEmpty();
        _protector.Unprotected.ShouldBe(0);
        requestJson.ShouldNotContain(Token);
    }

    [Test]
    public async Task ASubmitThatNamesNoNode_StoresTheFirstConfiguredNode_InItsOwnLetterCase_AndNeverANodeAUserAdded()
    {
        var settings = Settings();
        AddNode("Studio box");

        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { destPath = "results" }));
        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = "default", destPath = "other" }));

        _enqueued.Count.ShouldBe(2);
        _enqueued.ShouldAllBe(e => NodeIdOf(e.RequestJson) == "Default");
        _enqueued.ShouldAllBe(e => e.Payload.Node == new TaskNode("Default", "config", "Config A", null));
    }

    [Test]
    public async Task ARequestThatNamesTheDefaultAndOneThatNamesNone_HaveTheSameHash_SoTheSecondGetsTheFirstTask()
    {
        var settings = Settings();
        var runner = Runner(Tool(settings), settings);

        await runner.SubmitAsync(Submit(new { destPath = "results" }));
        await runner.SubmitAsync(Submit(new { destPath = "results", nodeId = "DEFAULT" }));

        _enqueued.Count.ShouldBe(2);
        _enqueued[1].Payload.RequestHash.ShouldBe(_enqueued[0].Payload.RequestHash);
    }

    [Test]
    public async Task WithNoConfiguredNode_ASubmitThatNamesNone_IsRefusedAsItAlwaysWas_EvenWhenTheOrganizationHasNodes()
    {
        var settings = Settings(withConfig: false);
        AddNode("Studio box");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Runner(Tool(settings), settings).SubmitAsync(Submit(new { destPath = "results" })));

        ex.Message.ShouldBe("No NodeODX processing node is configured.");
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task TheParametersOfARequestWithoutAny_BecomeAnObjectThatNamesTheNode()
    {
        var settings = Settings();
        var tool = Tool(settings);
        var ctx = new HeavyToolValidationContext(SourceDdb(_dir).Object, null, NullLogger.Instance);

        foreach (var parameters in new JsonElement[] { default, JsonDocument.Parse("null").RootElement, JsonDocument.Parse("[1]").RootElement })
        {
            var prepared = await tool.PrepareSubmitAsync(
                new HeavyToolRequest("photogrammetry", "2", Org, Ds, null, parameters), ctx, CancellationToken.None);

            prepared.Request.Params.ValueKind.ShouldBe(JsonValueKind.Object);
            prepared.Request.Params.GetProperty("nodeId").GetString().ShouldBe("Default");
            prepared.Node.ShouldBe(new TaskNode("Default", "config", "Config A"));
        }
    }

    [TestCase("nope")]
    [TestCase("o_aaaaaaaaaaaaaaaa")]
    public async Task AnIdThatIsUnknown_IsRefusedWith404AndTheOneSentence_AndNothingIsQueued(string id)
    {
        var settings = Settings();

        var ex = await Should.ThrowAsync<NotFoundException>(() =>
            Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" })));

        ex.Message.ShouldBe($"NodeODX node '{id}' is not configured.");
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task AnIdOfAnotherOrganization_AndOfADeletedNode_AreRefusedLikeAnUnknownOne()
    {
        var settings = Settings();
        var foreign = AddNode("Foreign", org: "other");
        var deleted = AddNode("Deleted");
        using (var db = _db.NewContext())
        {
            db.OrganizationProcessingNodes.Remove(db.OrganizationProcessingNodes.Single(n => n.NodeId == deleted));
            db.SaveChanges();
        }

        foreach (var id in (string[])[foreign, deleted])
        {
            var ex = await Should.ThrowAsync<NotFoundException>(() =>
                Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" })));
            ex.Message.ShouldBe($"NodeODX node '{id}' is not configured.");
        }

        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task WithTheFeatureOff_ForTheInstanceTheOrganizationOrTheRole_ANodeAUserAddedIsRefusedAsUnknown_AConfiguredOneRuns()
    {
        var id = AddNode("Studio box");
        var cases = new (ProcessingPlatformSettings Settings, bool RolesAllowed)[]
        {
            (Settings(s => s.AllowUserNodes = false), true),
            (Settings(s => s.AllowedOrgs = ["other"]), true),
            (Settings(s => s.AllowedRoles = ["admin"]), false)
        };

        foreach (var (settings, rolesAllowed) in cases)
        {
            var runner = Runner(Tool(settings), settings, rolesAllowed);

            var ex = await Should.ThrowAsync<NotFoundException>(() =>
                runner.SubmitAsync(Submit(new { nodeId = id, destPath = "results" })));
            ex.Message.ShouldBe($"NodeODX node '{id}' is not configured.");

            await runner.SubmitAsync(Submit(new { nodeId = "Default", destPath = "results" }));
        }

        _enqueued.Count.ShouldBe(cases.Length);
        _enqueued.ShouldAllBe(e => e.Payload.Node!.Source == "config");
    }

    [Test]
    public async Task ANodeWhoseTokenWasRejected_IsRefusedAtSubmit_WithTheTokenSentence_WithoutDialingIt_AndAnUnreachableOneIsNot()
    {
        var settings = Settings();
        var rejected = AddNode("Lightning", token: Token, verifyError: NodeSentences.TokenRejected);
        var unreachable = AddNode("Down", verifyError: "The node could not be reached: timed out after 30 s.");
        var runner = Runner(Tool(settings), settings);

        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            runner.SubmitAsync(Submit(new { nodeId = rejected, destPath = "results" })));
        await runner.SubmitAsync(Submit(new { nodeId = unreachable, destPath = "results" }));

        ex.Message.ShouldBe("The node rejected the token.");
        _enqueued.Single().Payload.Node!.Label.ShouldBe("Down");
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ARowTheRulesOfTheUrlNoLongerAllow_IsRefusedAtSubmit_WithoutDialingIt_AndIsBackWhenTheyAllowItAgain()
    {
        var id = AddNode("Lan box", "http://10.0.0.7:3000");
        var closed = Settings();
        var blockedHost = Settings(s =>
        {
            s.AllowInsecureNodeUrls = true;
            s.NodeAllowedHosts = ["spark1.webodm.net"];
        });
        var open = Settings(s => s.AllowInsecureNodeUrls = true);

        (await Should.ThrowAsync<BadRequestException>(() => Runner(Tool(closed), closed)
            .SubmitAsync(Submit(new { nodeId = id, destPath = "results" })))).Message.ShouldBe(NodeSentences.HttpsRequired);
        (await Should.ThrowAsync<BadRequestException>(() => Runner(Tool(blockedHost), blockedHost)
            .SubmitAsync(Submit(new { nodeId = id, destPath = "results" })))).Message.ShouldBe(NodeSentences.HostBlocked);
        _enqueued.ShouldBeEmpty();

        await Runner(Tool(open), open).SubmitAsync(Submit(new { nodeId = id, destPath = "results" }));

        _enqueued.Count.ShouldBe(1);
        _node.Invocations.ShouldBeEmpty();
    }

    [TestCase("url")]
    [TestCase("token")]
    [TestCase("Url")]
    public async Task AParameterThatCarriesTheAddressOrTheTokenOfANode_IsAValidationError(string member)
    {
        var settings = Settings();
        var parameters = new Dictionary<string, object> { ["destPath"] = "results", [member] = "https://evil.example" };

        var ex = await Should.ThrowAsync<InvalidFieldException>(() =>
            Runner(Tool(settings), settings).SubmitAsync(Submit(parameters)));

        ex.Field.ShouldBe(member);
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public void TheSchemaOfTheParameters_HasNoUrlAndNoToken_AndStaysClosed()
    {
        var schema = Tool(Settings()).InputSchema.RootElement;

        var properties = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToList();
        properties.ShouldNotContain("url");
        properties.ShouldNotContain("token");
        schema.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
    }

    // ---- The record is in the task from the moment it is queued ----

    [Test]
    public async Task TheNodeRecord_IsInTheRowOfTheTask_WhenItIsPublished_BeforeAnyWorkerStarts()
    {
        var settings = Settings();
        var id = AddNode("Studio box", "https://10.0.0.7:3000");
        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" }));
        var payload = _enqueued.Single().Payload;

        using var db = _db.NewContext();
        var writer = PublicationEnv.NewWriter(db);
        (await writer.PrepareForPublicationAsync("job-1", payload, DateTime.UtcNow, null)).ShouldBe(JobIndexPreparationResult.Inserted);
        (await writer.PrepareForPublicationAsync("job-2",
            new IndexPayload(Org, Ds, null, "u"), DateTime.UtcNow, null)).ShouldBe(JobIndexPreparationResult.Inserted);

        using var read = _db.NewContext();
        var row = read.JobIndices.AsNoTracking().Single(j => j.JobId == "job-1");
        row.CurrentState.ShouldBe("Indexing");
        (row.NodeId, row.NodeSource, row.NodeLabel, row.NodeHost).ShouldBe((id, "org", "Studio box", "10.0.0.7:3000"));
        var none = read.JobIndices.AsNoTracking().Single(j => j.JobId == "job-2");
        (none.NodeId, none.NodeSource, none.NodeLabel, none.NodeHost).ShouldBe((null, null, null, null));
    }

    [Test]
    public async Task TheNodeRecord_SurvivesThePublicationRecordOfTheJob_AndTheReplacementOfAStaleRow()
    {
        var payload = new IndexPayload(Org, Ds, null, "u", Node: new TaskNode("o_abcdefghabcdefgh", "org", "Studio box", "node.example"));

        var data = IndexedJobPublicationRecord.ForImmediate(payload, DateTime.UtcNow, "tasks").ToStateData();
        var parsed = IndexedJobPublicationRecord.TryParse(data);

        parsed.Record!.Payload.Node.ShouldBe(payload.Node);
        data.Values.ShouldContain(v => v.Contains("\"nodeId\""));
        IndexedJobPublicationRecord.ForImmediate(new IndexPayload(Org, Ds, null, "u"), DateTime.UtcNow, "tasks")
            .ToStateData().Values.ShouldAllBe(v => !v.Contains("node"));

        // A row left over from another job with the same id is replaced, node record included
        using var db = _db.NewContext();
        var writer = PublicationEnv.NewWriter(db);
        await writer.PrepareForPublicationAsync("job-1", new IndexPayload(Org, Ds, null, "u"), DateTime.UtcNow.AddMinutes(-5), null);
        (await writer.PrepareForPublicationAsync("job-1", payload, DateTime.UtcNow, null)).ShouldBe(JobIndexPreparationResult.Replaced);
        using var read = _db.NewContext();
        read.JobIndices.AsNoTracking().Single(j => j.JobId == "job-1").NodeLabel.ShouldBe("Studio box");
    }

    // ---- A retry keeps its node; a request of before the upgrade runs on the first configured node ----

    private static async Task<HeavyTaskAdmission> RetryAsync(HeavyTaskRunner runner, object storedParameters)
    {
        HeavyTaskAdmission? admitted = null;
        await runner.CheckSubmitAsync(Submit(storedParameters, user: "requester"), (admission, _) =>
        {
            admitted = admission;
            return Task.FromResult("failed-task");
        }, ownJobId: "failed-task");
        return admitted!;
    }

    [Test]
    public async Task ARetry_KeepsTheNodeOfTheStoredRequest_WhateverNodesWereAddedSince()
    {
        var settings = Settings();
        var older = AddNode("Older", created: DateTime.UtcNow.AddDays(-2));
        var runner = Runner(Tool(settings), settings);
        AddNode("Newer", created: DateTime.UtcNow);

        var admitted = await RetryAsync(runner, new { nodeId = older, destPath = "results" });

        admitted.Node.ShouldBe(new TaskNode(older, "org", "Older", "node.example"));
        admitted.Request.Params.GetProperty("nodeId").GetString().ShouldBe(older);
    }

    [Test]
    public async Task ARequestStoredWithoutANodeId_IsRetriedOnTheFirstConfiguredNode_NeverOnANodeAUserAddedLater()
    {
        var settings = Settings();
        var runner = Runner(Tool(settings), settings);
        AddNode("Added after the upgrade", created: DateTime.UtcNow.AddYears(-1));

        var admitted = await RetryAsync(runner, new { destPath = "results", name = "queued before the upgrade" });

        admitted.Node.ShouldBe(new TaskNode("Default", "config", "Config A"));
    }

    [Test]
    public async Task ARetryOfATaskWhoseNodeWasDeleted_IsRefusedWithTheSentenceOfAnUnknownNode()
    {
        var settings = Settings();
        var gone = AddNode("Gone");
        using (var db = _db.NewContext())
        {
            db.OrganizationProcessingNodes.Remove(db.OrganizationProcessingNodes.Single(n => n.NodeId == gone));
            db.SaveChanges();
        }

        var ex = await Should.ThrowAsync<NotFoundException>(() =>
            RetryAsync(Runner(Tool(settings), settings), new { nodeId = gone, destPath = "results" }));

        ex.Message.ShouldBe($"NodeODX node '{gone}' is not configured.");
    }

    // ---- A selection of files and folders (paths) ----

    private static readonly string[] ImagesAndControlFile = ["images", "gcp_list.txt"];
    private static readonly string[] SameSelectionOtherwiseSpelled = ["/gcp_list.txt", "images/", "images"];
    private static readonly string[] StoredSelection = ["gcp_list.txt", "images/"];
    private static readonly string[] ImagesFolder = ["images"];
    private static readonly string[] OneImage = ["images/a.jpg"];
    private static readonly string[] WholeDataset = [""];
    private static readonly string[] OnlyNotes = ["notes.json"];
    private static readonly string[] PhotoControlAndCameras = ["images/", "gcp_list.txt", "cameras.json"];
    private static readonly string[] SentNames = ["cameras.json", "gcp_list.txt", "a.jpg"];

    [Test]
    public async Task ASelection_IsStoredNormalizedAndSorted_SoItsOrderDoesNotChangeTheHash()
    {
        _files = ["images/a.jpg", "gcp_list.txt", "notes.txt"];
        var settings = Settings();
        var runner = Runner(Tool(settings), settings);

        await runner.SubmitAsync(Submit(new
            { paths = ImagesAndControlFile, exclude = Array.Empty<string>(), destPath = "results" }));
        await runner.SubmitAsync(Submit(new
            { paths = SameSelectionOtherwiseSpelled, destPath = "results" }));

        _enqueued.Count.ShouldBe(2);
        _enqueued[1].Payload.RequestHash.ShouldBe(_enqueued[0].Payload.RequestHash);
        var stored = JsonSerializer.Deserialize<HeavyToolRequest>(_enqueued[0].RequestJson)!.Params;
        stored.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).ShouldBe(StoredSelection);
        stored.TryGetProperty("exclude", out _).ShouldBeFalse();
        _enqueued[0].Payload.TargetLabel.ShouldBe("images/, gcp_list.txt \u2192 results");
    }

    [TestCase("folder")]
    [TestCase("images")]
    public async Task ASelectionWithAFolderOrImages_IsRefused_AndNothingIsQueued(string other)
    {
        _files = ["images/a.jpg"];
        var settings = Settings();
        var parameters = new Dictionary<string, object>
        {
            ["paths"] = ImagesFolder, ["destPath"] = "results",
            [other] = other == "images" ? OneImage : "images"
        };

        await Should.ThrowAsync<ArgumentException>(() =>
            Runner(Tool(settings), settings).SubmitAsync(Submit(parameters)));

        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task ASelectionWithoutImages_Starts_AndOneWithoutAnyFileIsRefused()
    {
        _files = ["notes.json"];
        var settings = Settings();
        var runner = Runner(Tool(settings), settings);

        await runner.SubmitAsync(Submit(new { paths = WholeDataset, destPath = "results" }));
        await Should.ThrowAsync<ArgumentException>(() => runner.SubmitAsync(Submit(new
            { paths = WholeDataset, exclude = OnlyNotes, destPath = "other" })));

        _enqueued.Count.ShouldBe(1);
    }

    [Test]
    public async Task TheCapOnImages_CountsTheImagesOfASelection_NotItsOtherFiles()
    {
        _files = ["a.jpg", "b.jpg", "gcp_list.txt", "cameras.json"];
        var settings = Settings(s => s.NodeOdx[0].MaxImages = 2);
        var runner = Runner(Tool(settings), settings);

        await runner.SubmitAsync(Submit(new { paths = WholeDataset, destPath = "results" }));
        _files = [.. _files, "c.jpg"];
        await Should.ThrowAsync<ArgumentException>(() => Runner(Tool(settings), settings)
            .SubmitAsync(Submit(new { paths = WholeDataset, destPath = "results" })));

        _enqueued.Count.ShouldBe(1);
    }

    [Test]
    public async Task ARunOfASelection_SendsEveryFileOfIt_WhateverItsType()
    {
        _files = ["images/a.jpg", "gcp_list.txt", "cameras.json"];
        var settings = Settings();
        SetUpNode();
        var log = new List<string>();

        await Tool(settings).ExecuteAsync(Stored(new { paths = PhotoControlAndCameras,
                destPath = "results" }), Execution().Object,
            new SyncProgress(p => { if (p.LogChunk != null) log.Add(p.LogChunk); }), CancellationToken.None);

        var sent = (IReadOnlyList<string>)_node.Invocations
            .Single(i => i.Method.Name == nameof(INodeOdxClient.CreateTaskAsync)).Arguments[2]!;
        sent.Select(p => Path.GetFileName(p)!).ShouldBe(SentNames);
        log.ShouldContain(line => line.StartsWith("Submitting 1 images and 2 other files "));
    }

    [Test]
    public async Task AFileOfTheIndexThatIsMissingOnDisk_FailsTheRunByItsDatasetPath_BeforeAnythingIsSent()
    {
        _files = ["images/a.jpg", "images/b.jpg"];
        var settings = Settings();
        var execution = Execution();
        File.Delete(Path.Combine(_dir, "source", "images", "b.jpg"));
        SetUpNode();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Tool(settings).ExecuteAsync(
            Stored(new { paths = ImagesFolder, destPath = "results" }), execution.Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None));

        ex.Message.ShouldContain("'images/b.jpg'");
        ex.Message.ShouldNotContain(_dir);
        CreateCalls.ShouldBe(0);
    }

    // ---- The worker ----

    private Mock<IHeavyToolExecutionContext> Execution(string? requestedBy = "requester")
    {
        var ctx = new Mock<IHeavyToolExecutionContext>();
        ctx.SetupGet(c => c.Ddb).Returns(SourceDdb(_dir).Object);
        ctx.SetupGet(c => c.Storage).Returns(UnlimitedStorageQuota.Instance);
        ctx.SetupGet(c => c.TaskId).Returns("task-1");
        ctx.SetupGet(c => c.RequestedBy).Returns(requestedBy);
        ctx.SetupGet(c => c.RequesterId).Returns(requestedBy);
        ctx.SetupGet(c => c.Dataset).Returns(new DatasetKey(Org, Guid.NewGuid()));
        ctx.SetupGet(c => c.WriteRecord).Returns(new FakeTaskWriteRecorder());
        return ctx;
    }

    private static HeavyToolRequest Stored(object parameters) =>
        new("photogrammetry", "2", Org, Ds, null, JsonSerializer.SerializeToElement(parameters));

    // A node that completes the task and returns a bundle with one file; every call it gets is kept, by the node it was made to
    private List<NodeOdxEndpoint> SetUpNode(Action? whileRunning = null)
    {
        var dialed = new List<NodeOdxEndpoint>();
        _node.Setup(n => n.CreateTaskAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string?>(), It.IsAny<IProgress<NodeOdxUploadProgress>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, string, IReadOnlyList<string>, string?, IProgress<NodeOdxUploadProgress>?,
                CancellationToken>((endpoint, _, _, _, _, _) =>
            {
                dialed.Add(endpoint);
                return Task.FromResult("uuid-1");
            });
        _node.Setup(n => n.GetTaskInfoAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, string, CancellationToken>((endpoint, _, _) =>
            {
                dialed.Add(endpoint);
                whileRunning?.Invoke();
                return Task.FromResult(new NodeOdxTaskInfo("uuid-1", NodeOdxTaskStatusCode.Completed, null, 100, 2));
            });
        _node.Setup(n => n.GetTaskOutputAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _node.Setup(n => n.DownloadAssetAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", "all.zip", It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, string, string, string, CancellationToken>((endpoint, _, _, dest, _) =>
            {
                dialed.Add(endpoint);
                using var fs = File.Create(dest);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                using var entry = zip.CreateEntry("odm_orthophoto/odm_orthophoto.tif").Open();
                entry.Write("ortho"u8);
                return Task.CompletedTask;
            });
        _node.Setup(n => n.RemoveTaskAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return dialed;
    }

    [Test]
    public async Task TheWorker_ResolvesTheNodeOnce_DecryptsTheTokenOnce_AndDialsTheSameEndpointForTheWholeRun()
    {
        var settings = Settings();
        var id = AddNode("Lightning", "https://one.example", Token);
        var dialed = SetUpNode(whileRunning: () =>
        {
            // The administrator moves the node and changes its token while the task runs
            using var db = _db.NewContext();
            var row = db.OrganizationProcessingNodes.Single(n => n.NodeId == id);
            row.Url = "https://two.example";
            row.ProtectedToken = _protector.Protect("another-token");
            row.Version++;
            db.SaveChanges();
        });

        await Tool(settings).ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        dialed.Count.ShouldBeGreaterThan(2);
        dialed.ShouldAllBe(e => e.Url == "https://one.example" && e.Token == Token && e.Guarded);
        _protector.Unprotected.ShouldBe(1);
    }

    [Test]
    public async Task TheWorkersCheckBeforeItRuns_DecryptsNothing()
    {
        var settings = Settings();
        var id = AddNode("Lightning", token: Token);

        await Tool(settings).ValidateAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object, CancellationToken.None);

        _protector.Unprotected.ShouldBe(0);
    }

    [Test]
    public async Task ARequestStoredBeforeTheUpgrade_RunsOnTheFirstConfiguredNode_OnTheWorker_EvenWithNodesAUserAdded()
    {
        var settings = Settings();
        AddNode("Added later", token: Token);
        var dialed = SetUpNode();

        await Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        dialed.ShouldAllBe(e => e.Id == "Default" && e.Url == "http://config-a.local:3000" && !e.Guarded);
    }

    [Test]
    public async Task ATaskQueuedWhoseNodeWasDeleted_FailsAtStartWithTheSentenceOfAnUnknownNode_AndDialsNothing()
    {
        var settings = Settings();
        var id = AddNode("Soon gone");
        using (var db = _db.NewContext())
        {
            db.OrganizationProcessingNodes.Remove(db.OrganizationProcessingNodes.Single(n => n.NodeId == id));
            db.SaveChanges();
        }

        var ex = await Should.ThrowAsync<NotFoundException>(() => Tool(settings)
            .ValidateAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object, CancellationToken.None));

        ex.Message.ShouldBe($"NodeODX node '{id}' is not configured.");
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ATaskQueuedBeforeAHostWasTakenOffTheList_FailsAtStartWithTheHostSentence_AndDialsNothing()
    {
        var settings = Settings(s => s.NodeAllowedHosts = ["spark1.webodm.net"]);
        var id = AddNode("Older", "https://older.example");

        var ex = await Should.ThrowAsync<BadRequestException>(() => Tool(settings)
            .ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
                new Progress<HeavyToolProgress>(), CancellationToken.None));

        ex.Message.ShouldBe(NodeSentences.HostBlocked);
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ACompletedRun_MarksTheNodeVerified_WithoutChangingItsVersion()
    {
        var settings = Settings();
        var id = AddNode("Flaky", verifyError: "The node could not be reached: connection refused.", version: 7);
        SetUpNode();

        await Tool(settings).ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        var row = Row(id);
        row.VerifiedAtUtc.ShouldNotBeNull();
        row.VerifyError.ShouldBeNull();
        row.Version.ShouldBe(7);
    }

    [Test]
    public async Task ARunThatCompletesAfterTheNodeWasChanged_LeavesWhatTheChangeStored()
    {
        var settings = Settings();
        var id = AddNode("Lightning", token: Token);
        SetUpNode(whileRunning: () =>
        {
            // The admin replaces the token with one the node rejects: the change stores its own state, as a save does
            using var db = _db.NewContext();
            var row = db.OrganizationProcessingNodes.Single(n => n.NodeId == id);
            row.Version++;
            row.VerifiedAtUtc = null;
            row.VerifyError = NodeSentences.TokenRejected;
            db.SaveChanges();
        });

        await Tool(settings).ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        var row = Row(id);
        row.VerifyError.ShouldBe("The node rejected the token.");
        row.VerifiedAtUtc.ShouldBeNull();
    }

    [Test]
    public async Task ARunOnAConfiguredNode_WritesNothingToAnyRow()
    {
        var settings = Settings();
        var id = AddNode("Untouched", verifyError: "The node could not be reached: connection refused.");
        SetUpNode();

        await Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        Row(id).VerifiedAtUtc.ShouldBeNull();
    }

    [Test]
    public async Task AFailedRun_NeverPutsTheTokenInTheErrorOrTheLog()
    {
        var settings = Settings();
        var id = AddNode("Lightning", token: Token);
        _node.Setup(n => n.CreateTaskAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string?>(), It.IsAny<IProgress<NodeOdxUploadProgress>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, string, IReadOnlyList<string>, string?, IProgress<NodeOdxUploadProgress>?,
                CancellationToken>((e, _, _, _, _, _) =>
                Task.FromResult("uuid-1"));
        _node.Setup(n => n.GetTaskInfoAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NodeOdxTaskInfo("uuid-1", NodeOdxTaskStatusCode.Failed,
                $"Error at https://node.example/task/new?token={Token}&x=1: boom {Token}", 10, 2));
        _node.Setup(n => n.GetTaskOutputAsync(It.IsAny<NodeOdxEndpoint>(), "uuid-1", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var log = new List<string>();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Tool(settings).ExecuteAsync(
            Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
            new SyncProgress(p => { if (p.LogChunk != null) log.Add(p.LogChunk); }), CancellationToken.None));

        ex.Message.ShouldNotContain(Token);
        ex.Message.ShouldNotContain("token=");
        ex.Message.ShouldContain("boom");
        log.ShouldAllBe(l => !l.Contains(Token));
    }

    // ---- A shared-token node: the token of the user the task is for ----

    private static ProcessingPlatformSettings WithShared(Action<ProcessingPlatformSettings>? tweak = null) =>
        Settings(s =>
        {
            s.NodeOdx.Add(new NodeOdxNodeConfig
            {
                Id = "Lightning", Url = "https://spark1.webodm.net", Title = "WebODM Lightning", RequiresUserToken = true
            });
            tweak?.Invoke(s);
        });

    private void AddCredential(string user, string token = Token, string? verifyError = null, int version = 3)
    {
        using var db = _db.NewContext();
        db.UserNodeCredentials.Add(new UserNodeCredential
        {
            UserId = user, ConfigNodeId = "Lightning", ProtectedToken = _protector.Protect(token),
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
            VerifiedAtUtc = verifyError == null ? DateTime.UtcNow : null, VerifyError = verifyError, Version = version
        });
        db.SaveChanges();
    }

    private UserNodeCredential Credential(string user)
    {
        using var db = _db.NewContext();
        return db.UserNodeCredentials.AsNoTracking().Single(c => c.UserId == user);
    }

    [Test]
    public async Task ASubmitOnASharedNode_WithTheTokenOfTheRequester_StoresTheIdAsConfigured_AndTheRecordWithItsTitleAndNoHost()
    {
        var settings = WithShared();
        AddCredential("writer");

        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = "lightning", destPath = "results" }));

        var (payload, requestJson) = _enqueued.ShouldHaveSingleItem();
        payload.Node.ShouldBe(new TaskNode("Lightning", "shared", "WebODM Lightning"));
        NodeIdOf(requestJson).ShouldBe("Lightning");
        requestJson.ShouldNotContain(Token);
        // A submit only checks: nothing is dialed and the token is not read
        _node.Invocations.ShouldBeEmpty();
        _protector.Unprotected.ShouldBe(0);
    }

    [Test]
    public async Task ASubmitOnASharedNode_WithoutATokenOfTheRequester_IsRefusedWithTheNeedsTokenSentence_WhoeverElseHasOne()
    {
        var settings = WithShared();
        AddCredential("someone-else");
        var runner = Runner(Tool(settings), settings);

        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" })));
        var anonymous = await Should.ThrowAsync<BadRequestException>(() =>
            runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }, user: null)));

        ex.Message.ShouldBe("Add your token for WebODM Lightning to use this node.");
        anonymous.Message.ShouldBe(ex.Message);
        _enqueued.ShouldBeEmpty();
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ASubmitOnASharedNode_WhoseTokenWasRejected_IsRefusedWithTheTokenSentence_AndAnUnreachableOneIsNot()
    {
        var settings = WithShared();
        AddCredential("rejected", verifyError: NodeSentences.TokenRejected);
        AddCredential("down", verifyError: "The node could not be reached: connection refused.");
        var runner = Runner(Tool(settings), settings);

        var ex = await Should.ThrowAsync<BadRequestException>(() =>
            runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }, user: "rejected")));
        await runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }, user: "down"));

        ex.Message.ShouldBe(NodeSentences.TokenRejected);
        _enqueued.ShouldHaveSingleItem().Payload.Node!.Source.ShouldBe("shared");
    }

    [Test]
    public async Task WhenTheRolesOfTheCallerExcludeTheNodesUsersAdd_ASharedNodeIsAsUnknownAsAnyId()
    {
        var settings = WithShared(s => s.AllowedRoles = ["admin"]);
        AddCredential("writer");

        var ex = await Should.ThrowAsync<NotFoundException>(() =>
            Runner(Tool(settings), settings, rolesAllowed: false).SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" })));

        ex.Message.ShouldBe("NodeODX node 'Lightning' is not configured.");
        _enqueued.ShouldBeEmpty();
    }

    [Test]
    public async Task ATaskOnASharedNode_IsTheRequestersOwn_TheSameRequestOfAnotherUserHasAnotherHash_AndOfTheSameUserTheSame()
    {
        var settings = WithShared();
        AddCredential("alice");
        AddCredential("bob");
        var runner = Runner(Tool(settings), settings);

        await runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }, user: "alice"));
        await runner.SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }, user: "bob"));
        await runner.SubmitAsync(Submit(new { destPath = "results", nodeId = "lightning" }, user: "alice"));

        _enqueued.Count.ShouldBe(3);
        var hashes = _enqueued.Select(e => e.Payload.RequestHash).ToList();
        hashes[0].ShouldNotBe(hashes[1], "a user is never given the active task of another, which runs on that user's credits");
        hashes[2].ShouldBe(hashes[0]);
    }

    [Test]
    public async Task ATaskOnAnOtherNode_HasTheSameHashForEveryUser_AsBefore()
    {
        var settings = WithShared();
        var org = AddNode("Studio box");
        var runner = Runner(Tool(settings), settings);

        foreach (var user in new[] { "alice", "bob" })
        {
            await runner.SubmitAsync(Submit(new { destPath = "results" }, user: user));
            await runner.SubmitAsync(Submit(new { nodeId = org, destPath = "results" }, user: user));
        }

        _enqueued.Select(e => e.Payload.RequestHash).Distinct().Count().ShouldBe(2);
    }

    [Test]
    public async Task ARetry_ResolvesTheSharedNodeWithTheTokenOfTheTasksUser_NotOfWhoeverRetries()
    {
        var settings = WithShared();
        AddCredential("requester");
        var runner = Runner(Tool(settings), settings);

        var admitted = await RetryAsync(runner, new { nodeId = "Lightning", destPath = "results" });

        admitted.Node.ShouldBe(new TaskNode("Lightning", "shared", "WebODM Lightning"));
    }

    [Test]
    public async Task TheWorker_RunsASharedNodeWithTheTokenOfTheUserTheTaskIsFor_DecryptingOnce_AndMarksThatTokenVerified()
    {
        var settings = WithShared();
        AddCredential("alice", "token-of-alice", verifyError: "The node could not be reached: timed out after 30 s.");
        AddCredential("bob", "token-of-bob", verifyError: "The node could not be reached: timed out after 30 s.");
        var dialed = SetUpNode();

        await Tool(settings).ExecuteAsync(Stored(new { nodeId = "Lightning", destPath = "results" }), Execution("alice").Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        dialed.Count.ShouldBeGreaterThan(2);
        dialed.ShouldAllBe(e => e.Url == "https://spark1.webodm.net" && e.Token == "token-of-alice" && e.Guarded && e.Id == "Lightning");
        _protector.Unprotected.ShouldBe(1);
        Credential("alice").VerifiedAtUtc.ShouldNotBeNull();
        Credential("alice").Version.ShouldBe(3);
        Credential("bob").VerifiedAtUtc.ShouldBeNull();
    }

    [Test]
    public async Task ATaskQueuedWhoseUserRemovedTheirToken_FailsAtStartWithTheNeedsTokenSentence_AndDialsNothing()
    {
        var settings = WithShared();

        var ex = await Should.ThrowAsync<BadRequestException>(() => Tool(settings)
            .ExecuteAsync(Stored(new { nodeId = "Lightning", destPath = "results" }), Execution("alice").Object,
                new Progress<HeavyToolProgress>(), CancellationToken.None));

        ex.Message.ShouldBe("Add your token for WebODM Lightning to use this node.");
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ARunThatCompletesAfterTheUserReplacedTheirToken_LeavesWhatTheReplacementStored()
    {
        var settings = WithShared();
        AddCredential("alice", version: 1);

        SetUpNode(whileRunning: () =>
        {
            using var db = _db.NewContext();
            var row = db.UserNodeCredentials.Single();
            row.Version++;
            row.VerifiedAtUtc = null;
            row.VerifyError = NodeSentences.TokenRejected;
            db.SaveChanges();
        });

        await Tool(settings).ExecuteAsync(Stored(new { nodeId = "Lightning", destPath = "results" }), Execution("alice").Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        Credential("alice").VerifyError.ShouldBe(NodeSentences.TokenRejected);
        Credential("alice").VerifiedAtUtc.ShouldBeNull();
    }

    // ---- The tasks a user has on nodes users define ----

    private static ProcessingPlatformSettings WithOrgAndSharedLimit(int? limit, Action<ProcessingPlatformSettings>? tweak = null) =>
        WithShared(s =>
        {
            s.MaxConcurrentTasksOnUserDefinedNodes = limit;
            tweak?.Invoke(s);
        });

    private void ActiveOnUserNodes(long count, string user = "writer") =>
        _index.Setup(q => q.CountActiveUserNodeTasksAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(count);

    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(3, false)]
    public async Task ASubmitOnAnOrganizationNode_IsAdmittedBelowTheLimitAndRefusedAtIt_WithTheQuotaAnswer(long active, bool admitted)
    {
        var settings = WithOrgAndSharedLimit(2);
        var id = AddNode("Studio box");
        ActiveOnUserNodes(active);

        var submit = () => Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" }));

        if (admitted)
        {
            await submit();
            _enqueued.ShouldHaveSingleItem();
            return;
        }

        var ex = await Should.ThrowAsync<HeavyTaskQuotaException>(submit);
        ex.Code.ShouldBe(HeavyTaskQuotaCode.Exceeded);
        ex.Message.ShouldBe(NodeSentences.TooManyOnUserNodes);
        _enqueued.ShouldBeEmpty();
        // Refused on what is stored: the node is never dialed
        _node.Invocations.ShouldBeEmpty();
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    public async Task ASubmitOnASharedTokenNode_IsBoundedByTheSameLimit(long active, bool admitted)
    {
        var settings = WithOrgAndSharedLimit(2);
        AddCredential("writer");
        ActiveOnUserNodes(active);

        var submit = () => Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = "Lightning", destPath = "results" }));

        if (admitted)
            await submit();
        else
            await Should.ThrowAsync<HeavyTaskQuotaException>(submit);
        _enqueued.Count.ShouldBe(admitted ? 1 : 0);
    }

    [Test]
    public async Task ASubmitOnAConfiguredNode_IsNeverCounted_WhateverTheUserHasOnNodesUsersDefine()
    {
        var settings = WithOrgAndSharedLimit(1);
        ActiveOnUserNodes(50);

        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { destPath = "results" }));

        _enqueued.ShouldHaveSingleItem().Payload.Node!.Source.ShouldBe("config");
        _index.Verify(q => q.CountActiveUserNodeTasksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(2, true)]
    [TestCase(3, false)]
    public async Task WithNoLimitSet_TheLimitIsTheNumberOfTasksAUserRunsAtOnce(long active, bool admitted)
    {
        var settings = WithOrgAndSharedLimit(null, s => s.MaxConcurrentTasksPerUser = 3);
        var id = AddNode("Studio box");
        ActiveOnUserNodes(active);

        var submit = () => Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" }));

        if (admitted)
            await submit();
        else
            await Should.ThrowAsync<HeavyTaskQuotaException>(submit);
    }

    [Test]
    public async Task ARetryOnAnOrganizationNode_IsCountedAsASubmitIs()
    {
        var settings = WithOrgAndSharedLimit(2);
        var id = AddNode("Studio box");
        var runner = Runner(Tool(settings), settings);

        // The failed task is not active: what is counted is the user's other tasks
        ActiveOnUserNodes(1, "requester");
        (await RetryAsync(runner, new { nodeId = id, destPath = "results" })).Node!.Source.ShouldBe("org");

        ActiveOnUserNodes(2, "requester");
        await Should.ThrowAsync<HeavyTaskQuotaException>(() => RetryAsync(runner, new { nodeId = id, destPath = "results" }));
    }

    [Test]
    public async Task TheCountOfTheIndex_HoldsTheActiveTasksOfTheUserOnNodesUsersDefine_AndNoOthers()
    {
        using (var db = _db.NewContext())
        {
            var n = 0;
            JobIndex Task(string user, string? source, string state = "Processing") => new()
            {
                JobId = $"job-{n++}", OrgSlug = Org, DsSlug = Ds, ToolId = "photogrammetry", ToolVersion = "2",
                CurrentState = state, CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow, UserId = user,
                NodeId = source == null ? null : "node", NodeSource = source
            };
            db.JobIndices.AddRange(
                Task("writer", "org"), Task("writer", "shared", "Waiting"), Task("writer", "shared", "Enqueued"),
                // Not counted: the operator's nodes, a task with no recorded node, finished tasks, another user's tasks
                Task("writer", "config"), Task("writer", null), Task("writer", "org", "Failed"),
                Task("writer", "shared", "Succeeded"), Task("another", "org"));
            db.SaveChanges();
        }

        using var read = _db.NewContext();
        (await new JobIndexQuery(read).CountActiveUserNodeTasksAsync("writer")).ShouldBe(3);
        (await new JobIndexQuery(read).CountActiveUserNodeTasksAsync("another")).ShouldBe(1);
        (await new JobIndexQuery(read).CountActiveUserNodeTasksAsync("nobody")).ShouldBe(0);
    }

    // ---- The most images a node takes in one task ----

    [Test]
    public async Task ASubmitWithAsManyImagesAsTheConfiguredCap_IsAccepted_OneMoreIsRefusedBeforeAnythingIsQueuedOrDialed()
    {
        var settings = Settings(s => s.NodeOdx[0].MaxImages = 3);
        _imageCount = 3;
        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { destPath = "results" }));
        _enqueued.ShouldHaveSingleItem();

        _enqueued.Clear();
        _imageCount = 4;
        var ex = await Should.ThrowAsync<ArgumentException>(() =>
            Runner(Tool(settings), settings).SubmitAsync(Submit(new { destPath = "results" })));

        ex.Message.ShouldBe(NodeSentences.TooManyImages(4, 3));
        ex.Message.ShouldContain("at most 3 images");
        ex.Message.ShouldNotContain("http");
        ex.Message.ShouldNotContain("\u2014");
        _enqueued.ShouldBeEmpty();
        _node.Invocations.ShouldBeEmpty();
    }

    [Test]
    public async Task ASubmitOnANodeWithNoConfiguredCap_HasNoLimit()
    {
        var settings = Settings();
        var id = AddNode("Studio box");
        _imageCount = 500;

        await Runner(Tool(settings), settings).SubmitAsync(Submit(new { nodeId = id, destPath = "results" }));

        _enqueued.ShouldHaveSingleItem();
    }

    private void NodeSays(int? maxImages) =>
        _node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NodeOdxInfo("2.4.0", 0, 1, "odx", null, maxImages));

    private int CreateCalls => _node.Invocations.Count(i => i.Method.Name == nameof(INodeOdxClient.CreateTaskAsync));

    [Test]
    public async Task TheWorker_AsksTheNodeItsCap_AcceptsAsManyImagesAsItSays_AndRefusesOneMoreBeforeTheUpload()
    {
        var settings = Settings();
        var id = AddNode("Lightning", "https://one.example", Token);
        SetUpNode();
        NodeSays(2);
        await Tool(settings).ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);
        CreateCalls.ShouldBe(1);

        _node.Invocations.Clear();
        _imageCount = 3;
        var ex = await Should.ThrowAsync<ArgumentException>(() => Tool(settings)
            .ExecuteAsync(Stored(new { nodeId = id, destPath = "results" }), Execution().Object,
                new Progress<HeavyToolProgress>(), CancellationToken.None));

        ex.Message.ShouldBe(NodeSentences.TooManyImages(3, 2));
        ex.Message.ShouldNotContain(Token);
        ex.Message.ShouldNotContain("one.example");
        CreateCalls.ShouldBe(0);
    }

    [Test]
    public async Task TheCapTheNodeSays_WinsOverTheConfiguredOne()
    {
        var settings = Settings(s => s.NodeOdx[0].MaxImages = 1);
        SetUpNode();
        NodeSays(10);

        await Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        CreateCalls.ShouldBe(1);
    }

    [Test]
    public async Task WhenTheNodeSaysNoCap_TheConfiguredOneHolds_AlsoWhenItsInfoCannotBeRead()
    {
        var settings = Settings(s => s.NodeOdx[0].MaxImages = 1);
        SetUpNode();
        NodeSays(null);
        await Should.ThrowAsync<ArgumentException>(() => Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }),
            Execution().Object, new Progress<HeavyToolProgress>(), CancellationToken.None));
        CreateCalls.ShouldBe(0);

        _node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        await Should.ThrowAsync<ArgumentException>(() => Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }),
            Execution().Object, new Progress<HeavyToolProgress>(), CancellationToken.None));
        CreateCalls.ShouldBe(0);
    }

    [Test]
    public async Task ANodeWithNoCapAnywhere_WhoseInfoCannotBeRead_IsStillUploadedTo()
    {
        var settings = Settings();
        SetUpNode();
        _node.Setup(n => n.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        _imageCount = 40;

        await Tool(settings).ExecuteAsync(Stored(new { destPath = "results" }), Execution().Object,
            new Progress<HeavyToolProgress>(), CancellationToken.None);

        CreateCalls.ShouldBe(1);
    }

    private sealed class SyncProgress(Action<HeavyToolProgress> report) : IProgress<HeavyToolProgress>
    {
        public void Report(HeavyToolProgress value) => report(value);
    }
}
