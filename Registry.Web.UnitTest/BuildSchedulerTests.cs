using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// <see cref="BuildScheduler"/> is the one place that queues builds: buildability comes from libddb (the build
/// manifest), the dataset is flagged pending before the first job, entries that arrive start the pending-build retry,
/// and the user a build runs as is resolved once (no site writes <c>user.Id</c> any more).
/// </summary>
[TestFixture]
public class BuildSchedulerTests
{
    private const string Folder = "/datasets/org/ds";

    private readonly List<string> _order = [];
    private readonly List<IndexPayload> _payloads = [];
    private Mock<IBackgroundJobsProcessor> _jobs = null!;
    private Mock<IPendingBuildFlag> _pending = null!;
    private Mock<IPendingBuildRetry> _retries = null!;
    private Mock<IDDB> _ddb = null!;

    [SetUp]
    public void SetUp()
    {
        _order.Clear();
        _payloads.Clear();
        _jobs = new Mock<IBackgroundJobsProcessor>();
        _jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Action<DdbJobs>>, IndexPayload>((_, p) =>
            {
                _order.Add("job");
                _payloads.Add(p);
            })
            .Returns(() => "job-" + _payloads.Count);
        _pending = new Mock<IPendingBuildFlag>();
        _pending.Setup(p => p.SetDatasetHasPendingBuilds("org", "ds", true))
            .Callback(() => _order.Add("flag")).Returns(Task.CompletedTask);
        _retries = new Mock<IPendingBuildRetry>();
        _retries.Setup(r => r.StartIfRetryableAsync(It.IsAny<BuildTarget>()))
            .Callback(() => _order.Add("retry")).ReturnsAsync("coordinator");
        _ddb = new Mock<IDDB>();
        _ddb.SetupGet(d => d.DatasetFolderPath).Returns(Folder);
        _ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> paths) => paths
                .Select(p => p.EndsWith(".tif", StringComparison.Ordinal)
                    ? TestBuilds.Build(Folder, p, EntryType.GeoRaster, "h-" + p, BuildState.None)
                    : TestBuilds.NotBuildable(p))
                .ToArray());
    }

    private BuildTarget Target => new(_ddb.Object, new DatasetKey("org", Guid.NewGuid()), "org", "ds");

    private BuildScheduler Scheduler(string? requester = "u", IJobIndexQuery? jobIndex = null) =>
        TestJobs.Scheduler(_jobs.Object, _pending.Object, userId: requester, retries: _retries.Object,
            jobIndex: jobIndex);

    // A job index whose unfinished build tasks are those of `activePaths`, and whose latest build of each path of
    // `failedPaths` failed
    private static IJobIndexQuery JobIndex(string[] activePaths, params string[] failedPaths)
    {
        var index = new Mock<IJobIndexQuery>();
        index.Setup(x => x.GetActivePathsAsync("org", "ds", "build", It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, IReadOnlyCollection<string> asked,
                System.Threading.CancellationToken _) => asked.Where(activePaths.Contains).ToHashSet());
        index.WithLatestJobsFrom("org", "ds", [.. failedPaths.Select(p => new Registry.Web.Data.Models.JobIndex
        {
            JobId = "f-" + p, OrgSlug = "org", DsSlug = "ds", Path = p, ToolId = "build", CurrentState = "Failed",
            CreatedAtUtc = DateTime.UtcNow
        })]);
        return index.Object;
    }

    // A shapefile `name`.shp whose build libddb dropped, with its companions (built by the build of the .shp), and the
    // built raster done.tif
    private void Shapefile(string folder, string name)
    {
        var shp = folder + name + ".shp";
        var main = TestBuilds.Build(Folder, shp, EntryType.Vector, "h-" + shp, BuildState.None);
        var builds = new Dictionary<string, EntryBuildArtifacts>(StringComparer.Ordinal)
        {
            [shp] = main,
            [folder + "done.tif"] = TestBuilds.Build(Folder, folder + "done.tif", EntryType.GeoRaster, "h-done",
                BuildState.Complete)
        };
        foreach (var companion in new[] { ".dbf", ".shx", ".prj" })
            builds[folder + name + companion] = new EntryBuildArtifacts
                { Path = folder + name + companion, Exists = true, Hash = "h" + companion, Build = main.Build };
        _ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>()))
            .Returns((IReadOnlyList<string> paths) =>
                paths.Select(p => builds.TryGetValue(p, out var b) ? b : TestBuilds.NotBuildable(p)).ToArray());
        _ddb.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>()))
            .Returns((EntryQuery q) => q.Recursive || q.Path != folder.TrimEnd('/')
                ? []
                : builds.Keys.Select(p => new EntrySummary
                {
                    Path = p, Hash = "h",
                    Type = p.EndsWith(".shp", StringComparison.Ordinal) ? EntryType.Vector
                        : p.EndsWith(".tif", StringComparison.Ordinal) ? EntryType.GeoRaster : EntryType.Generic
                }).ToArray());
    }

    /// <summary>A shapefile and its companions that are not built get one build, of the .shp, with its hash.</summary>
    [Test]
    public async Task QueueUnbuilt_AMainFileAndItsCompanions_GetOneBuildOfTheMainFile()
    {
        Shapefile("", "site");

        var queued = await Scheduler().QueueUnbuiltAsync(Target, ["site.prj", "site.dbf", "site.shp", "done.tif"]);

        queued.Select(b => (b.Path, b.Hash)).ShouldBe([("site.shp", "h-site.shp")]);
    }

    /// <summary>A companion alone gets the build of its main file, queued for the main file (its status reads it).</summary>
    [Test]
    public async Task QueueUnbuilt_ACompanionAlone_QueuesTheBuildOfItsMainFile()
    {
        Shapefile("", "site");

        (await Scheduler().QueueUnbuiltAsync(Target, ["site.prj"])).Select(b => b.Path).ShouldBe(["site.shp"]);
    }

    [TestCase("site.shp")]
    [TestCase("site.dbf")]
    public async Task QueueUnbuilt_AMainFileThatATaskBuilds_GetsNoSecondBuild(string taskPath)
    {
        Shapefile("", "site");

        (await Scheduler(jobIndex: JobIndex([taskPath])).QueueUnbuiltAsync(Target, ["site.shp", "site.dbf"]))
            .ShouldBeEmpty();
        _order.ShouldBeEmpty();
    }

    /// <summary>A file that arrives is built whatever its path's builds did before.</summary>
    [Test]
    public async Task QueueUnbuilt_AfterAFailedBuild_QueuesIt()
    {
        Shapefile("", "site");

        (await Scheduler(jobIndex: JobIndex([], "site.shp")).QueueUnbuiltAsync(Target, ["site.shp"]))
            .Select(b => b.Path).ShouldBe(["site.shp"]);
    }

    /// <summary>
    /// A build that succeeded and left its entry unbuilt is followed by one build when the build key of the entry is not the
    /// one the build was queued for (a georeference sidecar arrived) or the job carries none, and that build carries the key.
    /// Under the same key there is none: each build would end like the one before it, without end.
    /// </summary>
    [TestCase("h-model", true)]
    [TestCase(null, true)]
    [TestCase("h-model-georef", false)]
    public async Task QueueLeftUnbuilt_QueuesOneBuild_UnlessTheEntryStillHasTheKeyTheBuildWasQueuedFor(string? endedKey,
        bool queues)
    {
        _ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>()))
            .Returns([TestBuilds.Keyed(Folder, "model.obj", EntryType.Model, "h-model", "h-model-georef", BuildState.None)]);

        var queued = await Scheduler().QueueLeftUnbuiltAsync(Target, "model.obj", endedKey, new BuildOrigin("u"));

        (queued != null).ShouldBe(queues);
        _payloads.Select(p => p.BuildKey).ShouldBe(queues ? ["h-model-georef"] : []);
    }

    /// <summary>
    /// The folder of a removed companion is listed (its own files only) and its main file that libddb left without a
    /// build gets one; a file built is not built again, and two paths of one folder list it once.
    /// </summary>
    [Test]
    public async Task QueueUnbuiltBeside_ListsEachFolderOnce_AndQueuesItsMainFilesThatAreNotBuilt()
    {
        Shapefile("in/", "site");

        var queued = await Scheduler().QueueUnbuiltBesideAsync(Target, ["in/site.dbf", "in/old.dbf"]);

        queued.Select(b => b.Path).ShouldBe(["in/site.shp"]);
        _ddb.Verify(d => d.FindSummaries(It.Is<EntryQuery>(q => q.Path == "in" && !q.Recursive)), Times.Once);
        _ddb.Verify(d => d.FindSummaries(It.IsAny<EntryQuery>()), Times.Once);
    }

    /// <summary>A build that failed is not repeated because another file of its folder went.</summary>
    [Test]
    public async Task QueueUnbuiltBeside_LeavesAMainFileWhoseLastBuildFailed()
    {
        Shapefile("in/", "site");

        (await Scheduler(jobIndex: JobIndex([], "in/site.shp")).QueueUnbuiltBesideAsync(Target, ["in/x.dbf"]))
            .ShouldBeEmpty();
    }

    [Test]
    public async Task QueueUnbuiltBeside_OfTheRoot_ListsTheRoot()
    {
        Shapefile("", "site");

        (await Scheduler().QueueUnbuiltBesideAsync(Target, ["site.dbf"])).Select(b => b.Path).ShouldBe(["site.shp"]);
        _ddb.Verify(d => d.FindSummaries(It.Is<EntryQuery>(q => q.Path == "" && !q.Recursive)), Times.Once);
    }

    [Test]
    public async Task QueueBuildable_QueuesTheBuildableOnes_AfterOneFlag()
    {
        var queued = await Scheduler().QueueBuildableAsync(Target, ["a.tif", "b.jpg", "c.tif"]);

        queued.Select(b => b.Path).ShouldBe(["a.tif", "c.tif"]);
        _order.ShouldBe(["flag", "job", "job"]);
        _payloads.Select(p => (p.Path, p.Hash, p.UserId)).ShouldBe([("a.tif", "h-a.tif", "u"), ("c.tif", "h-c.tif", "u")]);
        _ddb.Verify(d => d.GetBuildArtifacts(It.IsAny<IReadOnlyList<string>>()), Times.Once, "one manifest call");
    }

    [Test]
    public async Task QueueBuildable_NothingBuildable_NeitherFlagsNorQueues()
    {
        (await Scheduler().QueueBuildableAsync(Target, ["b.jpg"])).ShouldBeEmpty();
        _order.ShouldBeEmpty();
    }

    [Test]
    public async Task Origin_NamesTheUserAndTheParentTask()
    {
        await Scheduler().QueueBuildableAsync(Target, ["a.tif"], new BuildOrigin(null, "task-7"));

        _payloads.Single().UserId.ShouldBeNull();
        _payloads.Single().ParentJobId.ShouldBe("task-7");
    }

    [Test]
    public async Task WithoutAUser_TheBuildRunsAsTheService()
    {
        // Push and the remote import wrote user.Id: a request without a user threw
        await Scheduler(requester: null).QueueAsync(Target, "a.tif", "h");

        _payloads.Single().UserId.ShouldBeNull();
    }

    [Test]
    public async Task QueueAdded_QueuesTheBuildableOnes_ThenStartsThePendingRetryOnce()
    {
        var target = Target;

        var queued = await Scheduler().QueueAddedAsync(target, ["a.tif", "b.jpg"]);

        queued.Select(b => b.Path).ShouldBe(["a.tif"]);
        _order.ShouldBe(["flag", "job", "retry"]);
        _retries.Verify(r => r.StartIfRetryableAsync(target), Times.Once);
    }

    /// <summary>
    /// A file nothing builds (the .mtl of an .obj that waits for it) queues no build whose end would retry the pending
    /// builds: its arrival starts the retry itself (red before: only the hourly sweep found it).
    /// </summary>
    [Test]
    public async Task QueueAdded_NothingBuildable_StillStartsThePendingRetry()
    {
        (await Scheduler().QueueAddedAsync(Target, ["model.mtl"])).ShouldBeEmpty();

        _order.ShouldBe(["retry"]);
    }

    [Test]
    public async Task RetryPending_IsTheRetryOfTheDataset()
    {
        var target = Target;

        (await Scheduler().RetryPendingAsync(target)).ShouldBe("coordinator");

        _retries.Verify(r => r.StartIfRetryableAsync(target), Times.Once);
        _payloads.ShouldBeEmpty("the retry queues its own coordinator");
    }

    [Test]
    public async Task QueueDataset_FlagsThenQueuesTheWholeDataset()
    {
        await Scheduler().QueueDatasetAsync(Target, force: true);

        _order.ShouldBe(["flag", "job"]);
        _payloads.Single().Path.ShouldBeNull();
    }

    [TestCase(false, nameof(DdbJobs.Build))]
    [TestCase(true, nameof(DdbJobs.RebuildInBackground))]
    public void QueueDeferred_QueuesABuildOrABackgroundRebuild_WithoutTouchingTheFlag(bool background, string method)
    {
        var payload = new IndexPayload("org", "ds", "h", "service", null, "a.tif");
        var methods = new List<string>();
        // The build of an entry is queued with an open write record: the payload otherwise as given
        var queued = payload with { WriteRecordJson = new TaskWriteRecord().ToJson() };
        _jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<DdbJobs>>>(), queued))
            .Callback<Expression<Action<DdbJobs>>, IndexPayload>((job, _) =>
                methods.Add(((MethodCallExpression)job.Body).Method.Name))
            .Returns("job-1");

        Scheduler().QueueDeferred(new DatasetKey("org", Guid.NewGuid()), "a.tif", background, payload).ShouldBe("job-1");

        methods.ShouldBe([method]);
        _pending.Verify(p => p.SetDatasetHasPendingBuilds(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never, "the entry was found through the flag");
    }
}
