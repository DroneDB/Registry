using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Builds;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: a folder uploaded several files at a time can index a model before its georeference sidecar
/// (an ODM odm_texturing/ before odm_georeferencing/coords.txt). libddb georeferences the model when the sidecar
/// arrives and reports it among the entries the write changed; its build key is then the one of its georeference, under
/// which nothing is built. The upload of the sidecar queues a build of the model, which nothing queued before (the
/// upload only queued builds of its own paths), so its geo-positioned 3D tiles were never built.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~ChangedEntryBuildsNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class ChangedEntryBuildsNativeTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private const string Model = "project/odm_texturing/odm_textured_model_geo.obj";
    private const string Coords = "project/odm_georeferencing/coords.txt";

    private readonly NativeDdbWrapper _wrapper = new();
    private string _root = null!;
    private Guid _ref;
    private DDB _ddb = null!;
    private TestDb<RegistryContext> _db = null!;
    private RecordedBuilds _jobs = null!;
    private BuildArtifactResolver _artifacts = null!;
    private ServiceProvider _services = null!;
    private DatasetIndexQueue _queue = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "changedbuilds-" + Guid.NewGuid().ToString("N"));
        _ref = Guid.NewGuid();
        var folder = Path.Combine(_root, Org, _ref.ToString());
        Directory.CreateDirectory(folder);
        _ddb = new DDB(folder, _wrapper);
        _ddb.Init();

        _db = TestDb.CreateFile<RegistryContext>();
        await using (var context = _db.NewContext())
        {
            var org = Seed.Organization(context, Org);
            Seed.Dataset(context, org, Ds, _ref);
            await context.SaveChangesAsync();
        }

        _jobs = new RecordedBuilds();
        _artifacts = TestPorts.Artifacts(_wrapper);
        var ddbManager = new DdbManager(
            TestSettings.Options<StorageOptions>(new AppSettings { DatasetsPath = _root, EnableStorageLimiter = false }),
            NullLogger<DdbManager>.Instance, _wrapper);

        // What a batch of the queue resolves in its scope: the datasets, and the builds of the entries it changed
        var services = new ServiceCollection();
        services.AddSingleton<IDdbManager>(ddbManager);
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(_ => TestJobs.Scheduler(_jobs, artifacts: _artifacts));
        services.AddScoped(sp => new ChangedEntryBuilds(sp.GetRequiredService<BuildScheduler>(), _artifacts,
            sp.GetRequiredService<RegistryContext>(), NullLogger<ChangedEntryBuilds>.Instance));
        services.AddLogging();
        services.AddScoped<IndexBatchServices>();
        _services = services.BuildServiceProvider();
        _queue = new DatasetIndexQueue(_services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DatasetIndexQueue>.Instance, Microsoft.Extensions.Options.Options.Create(new IndexQueueSettings()));
    }

    [TearDown]
    public async Task TearDown()
    {
        _queue.Dispose();
        await _services.DisposeAsync();
        _artifacts.Dispose();
        _wrapper.ReleaseConnections(_ddb.DatasetFolderPath);
        _db.Dispose();
        Directory.Delete(_root, true);
    }

    private DatasetKey Key => new(Org, _ref);

    // A file of the upload, written to the dataset folder and indexed through the queue, as an upload indexes it
    private async Task<Entry> UploadAsync(string path, string content)
    {
        var local = Path.Combine(_ddb.DatasetFolderPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, content);
        return await _queue.EnqueueAsync(Key, path);
    }

    // Returns once the batches enqueued before ran whole (the builds they queue too): a lane runs its batches one
    // after the other, and this one comes after
    private async Task DrainedAsync() =>
        await UploadAsync("drained-" + Guid.NewGuid().ToString("N") + ".txt", "probe");

    [Test]
    public async Task TheCoordsTxtUploadedAfterTheModel_QueuesABuildOfTheModelUnderItsGeoreferencedKey()
    {
        var model = await UploadAsync(Model, "v 0 0 0\nv 10 0 0\nv 10 10 0\nf 1 2 3\n");
        var localKey = _artifacts.GetBuild(_ddb, Model).Build!.BuildKey;
        localKey.ShouldBe(model.Hash, "in local space the build is named by the content");
        _jobs.Paths.ShouldBeEmpty("the queue builds no file of its own write (the upload does)");

        await UploadAsync(Coords, "WGS84 UTM 15N\n500000 4500000\n");
        await DrainedAsync();

        _ddb.GetEntry(Model)!.Properties!["georeferenced"].GetBoolean().ShouldBeTrue();
        var build = _artifacts.GetBuild(_ddb, Model);
        build.Build!.BuildKey.ShouldNotBe(localKey);
        build.Build.BuildKey.ShouldStartWith(model.Hash + "-");
        build.Build.State.ShouldBe(BuildState.None, "nothing is built under the key of the georeference yet");
        _jobs.Paths.ShouldBe([Model], "one build of the model, which the write of its coords.txt changed");
        _jobs.Payloads.Single().DsSlug.ShouldBe(Ds);
        _jobs.Payloads.Single().Hash.ShouldBe(model.Hash);
    }

    [Test]
    public async Task AWriteThatChangesNoOtherEntry_QueuesNoBuild()
    {
        await UploadAsync(Model, "v 0 0 0\nv 10 0 0\nv 10 10 0\nf 1 2 3\n");
        await UploadAsync("project/readme.txt", "x");
        await DrainedAsync();

        _jobs.Paths.ShouldBeEmpty();
    }

    // The builds the scheduler queues, none of which runs
    private sealed class RecordedBuilds : IBackgroundJobsProcessor
    {
        private readonly List<IndexPayload> _payloads = [];

        public IReadOnlyList<IndexPayload> Payloads => _payloads;

        public IReadOnlyList<string?> Paths => [.. _payloads.Select(p => p.Path)];

        public string EnqueueIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta) => Record(meta);

        public string EnqueueIndexed<T>(Expression<Func<T, Task>> methodCall, IndexPayload meta) => Record(meta);

        public string ScheduleIndexed<T>(Expression<Action<T>> methodCall, IndexPayload meta, TimeSpan delay) =>
            Record(meta);

        public string Enqueue<T>(Expression<Func<T, Task>> methodCall) => throw new NotSupportedException();

        public string Schedule<T>(Expression<Action<T>> methodCall, TimeSpan delay) => throw new NotSupportedException();

        public string Schedule<T>(Expression<Func<T, Task>> methodCall, TimeSpan delay) =>
            throw new NotSupportedException();

        public bool Delete(string jobId) => false;

        public bool Delete(string jobId, string fromState) => false;

        public bool Requeue(string jobId) => false;

        public JobStatus GetJobStatus(string jobId) => JobStatus.Enqueued;

        public StoredJob? GetStoredJob(string jobId) => null;

        public string? GetJobParameter(string jobId, string name) => null;

        private string Record(IndexPayload meta)
        {
            _payloads.Add(meta);
            return _payloads.Count.ToString(CultureInfo.InvariantCulture);
        }
    }
}
