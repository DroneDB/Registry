using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Models;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The builds of the entries an index write changed besides its own (<see cref="ChangedEntryBuilds"/>): each one that
/// is buildable and not built, never one a file of the write builds as its sidecar (the drawing of a .prj, which the
/// build of the .prj builds), and nothing for a dataset that is gone.
/// </summary>
[TestFixture]
public class ChangedEntryBuildsTests
{
    private const string Org = "org";
    private const string Ds = "ds";

    private TestDb<RegistryContext> _db = null!;
    private Guid _ref;
    private Mock<IBuildArtifactResolver> _artifacts = null!;
    private readonly List<string?> _queued = [];
    private RegistryContext _context = null!;

    [SetUp]
    public async Task SetUp()
    {
        _queued.Clear();
        _ref = Guid.NewGuid();
        _db = TestDb.CreateFile<RegistryContext>();
        await using (var context = _db.NewContext())
        {
            Seed.Dataset(context, Seed.Organization(context, Org), Ds, _ref);
            await context.SaveChangesAsync();
        }
        _context = _db.NewContext();

        // The manifest: a .prj built as its drawing, the drawing and a model not built, a built raster
        _artifacts = new Mock<IBuildArtifactResolver>();
        _artifacts.Setup(a => a.GetBuilds(It.IsAny<IDDB>(), It.IsAny<IReadOnlyList<string>>()))
            .Returns((IDDB _, IReadOnlyList<string> paths) => [.. paths.Select(Build)]);
    }

    [TearDown]
    public void TearDown()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private static EntryBuildArtifacts Build(string path) => path switch
    {
        "map.prj" => new() { Path = path, Build = new EntryBuild { Buildable = true, Source = "map.dxf", Hash = "d" } },
        "built.tif" => new()
        {
            Path = path, Build = new EntryBuild { Buildable = true, Source = path, Hash = "t", State = BuildState.Complete }
        },
        "notes.txt" => new() { Path = path, Build = new EntryBuild { Buildable = false } },
        _ => new() { Path = path, Build = new EntryBuild { Buildable = true, Source = path, Hash = "h" } }
    };

    private ChangedEntryBuilds Builds()
    {
        var jobs = new Mock<IBackgroundJobsProcessor>();
        jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Func<Registry.Web.Services.Jobs.DdbJobs, Task>>>(),
                It.IsAny<IndexPayload>()))
            .Returns((Expression<Func<Registry.Web.Services.Jobs.DdbJobs, Task>> _, IndexPayload meta) =>
            {
                _queued.Add(meta.Path);
                return _queued.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
        jobs.Setup(j => j.EnqueueIndexed(It.IsAny<Expression<Action<Registry.Web.Services.Jobs.DdbJobs>>>(),
                It.IsAny<IndexPayload>()))
            .Returns((Expression<Action<Registry.Web.Services.Jobs.DdbJobs>> _, IndexPayload meta) =>
            {
                _queued.Add(meta.Path);
                return _queued.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
        return new ChangedEntryBuilds(TestJobs.Scheduler(jobs.Object, artifacts: _artifacts.Object), _artifacts.Object,
            _context, NullLogger<ChangedEntryBuilds>.Instance);
    }

    [Test]
    public async Task TheChangedEntriesThatAreNotBuilt_AreQueued_ButNotOneAFileOfTheWriteBuilds()
    {
        var queued = await Builds().QueueAsync(new DatasetKey(Org, _ref), Mock.Of<IDDB>(),
            ["coords.txt", "map.prj"], ["model.obj", "map.dxf", "built.tif", "notes.txt"]);

        queued.Select(b => b.Path).ShouldBe(["model.obj"]);
        _queued.ShouldBe(["model.obj"]);
    }

    [Test]
    public async Task NoChangedEntry_OrADatasetThatIsGone_QueuesNothing()
    {
        (await Builds().QueueAsync(new DatasetKey(Org, _ref), Mock.Of<IDDB>(), ["coords.txt"], [])).ShouldBeEmpty();
        (await Builds().QueueAsync(new DatasetKey(Org, Guid.NewGuid()), Mock.Of<IDDB>(), ["coords.txt"],
            ["model.obj"])).ShouldBeEmpty();
        _queued.ShouldBeEmpty();
    }
}
