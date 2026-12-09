using Hangfire;
using Hangfire.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Utilities;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Builds;

namespace Registry.Web.Test.Support;

/// <summary>
/// The background-job services of a test, built the way DI builds them: on a job storage of the
/// test's own (an in-memory one unless given), never on <c>JobStorage.Current</c>.
/// </summary>
public static class TestJobs
{
    /// <summary>A fresh in-memory job storage.</summary>
    public static JobStorage NewStorage() => new InMemoryStorage();

    /// <summary>The pending-build service over the test's collaborators.</summary>
    public static BuildPendingService BuildPendingService(RegistryContext context, IDdbManager ddbManager,
        IBackgroundJobsProcessor jobs, ICacheManager cache, JobStorage? storage = null) =>
        new(new DatasetSweep(context), ddbManager, jobs, cache, storage ?? NewStorage(),
            NullLogger<BuildPendingService>.Instance);

    /// <summary>
    /// The dataset jobs (<see cref="Services.Jobs.DdbJobs"/>) over loose mocks unless given: what a heavy
    /// tool's <c>Builds</c> runs inline.
    /// </summary>
    public static DdbJobs DdbJobs(IDdbManager? ddbManager = null, IBackgroundJobsProcessor? jobs = null,
        JobStorage? storage = null, HostResourceBudget? budget = null)
    {
        var manager = ddbManager ?? Mock.Of<IDdbManager>();
        var pending = new PendingBuildEnqueuer(Scheduler(jobs), Mock.Of<IJobIndexQuery>(),
            manager, storage ?? NewStorage(), System.TimeProvider.System);
        return new DdbJobs(manager, pending, new Registry.Adapters.FileSystem(), NullLogger<DdbJobs>.Instance,
            budget ?? Budget());
    }

    /// <summary>
    /// Which succeeded build tasks wait for files (<see cref="Services.PlatformTasks.BuildTaskWaits"/>), with the real
    /// classifier over <paramref name="artifacts"/> (libddb's manifest through the fake's entry types unless given).
    /// </summary>
    public static Services.PlatformTasks.BuildTaskWaits BuildTaskWaits(RegistryContext context,
        IBuildArtifactResolver? artifacts = null, IDdbManager? ddbManager = null) =>
        new(new Services.BuildNotifications.BuildOutcomeClassifier(artifacts ?? TestPorts.Artifacts()),
            ddbManager ?? Mock.Of<IDdbManager>(), context,
            NullLogger<Services.PlatformTasks.BuildTaskWaits>.Instance);

    /// <summary>
    /// The build a queued build waits behind (<see cref="Services.PlatformTasks.BuildTurns"/>), with the real queue
    /// rule (the build tool runs a native build, the other heavy tools do not) over <paramref name="servers"/> (no
    /// worker on any queue unless given).
    /// </summary>
    public static Services.PlatformTasks.BuildTurns BuildTurns(ILiveJobServers? servers = null) =>
        new(new BuildQueueRoutingFilter((toolId, _) => toolId == Services.HeavyTasks.HeavyToolIds.Build),
            servers ?? new FakeLiveJobServers());

    /// <summary>
    /// The one stop of a task (<see cref="Services.PlatformTasks.TaskCanceller"/>) on the test's database: the real
    /// job index writer and write record store, <paramref name="jobs"/> as the job store and a loose rollback unless given.
    /// </summary>
    public static Services.PlatformTasks.TaskCanceller Canceller(RegistryContext context, IBackgroundJobsProcessor jobs,
        ITaskRollback? rollback = null) =>
        new(jobs, new JobIndexWriter(context, NullLogger<JobIndexWriter>.Instance, Mock.Of<Services.Caching.IRecordCache>()),
            new TaskWriteRecordStore(context, Mock.Of<Services.Caching.IRecordCache>(),
                NullLogger<TaskWriteRecordStore>.Instance),
            rollback ?? Mock.Of<ITaskRollback>(), NullLogger<Services.PlatformTasks.TaskCanceller>.Instance);

    /// <summary>
    /// The cleanup of deleted datasets over the test's database: <paramref name="servers"/> are the live job servers (none
    /// unless given), and its job cancels go to <paramref name="jobs"/>.
    /// </summary>
    public static DatasetCleanupService Cleanup(RegistryContext context, IBackgroundJobsProcessor jobs,
        IDdbManager ddbManager, ILiveJobServers? servers = null) =>
        new(context, ddbManager, Canceller(context, jobs), servers ?? new FakeLiveJobServers(),
            NullLogger<DatasetCleanupService>.Instance);

    /// <summary>
    /// What a rescan rebuilds (<see cref="RescanRebuild"/>) on the test's database; the builds it queues after a stopped
    /// rebuild go to <paramref name="jobs"/> (a loose mock unless given).
    /// </summary>
    public static RescanRebuild Rebuild(RegistryContext context, IBackgroundJobsProcessor? jobs = null,
        IDatasetCacheInvalidator? caches = null) =>
        new(caches ?? Mock.Of<IDatasetCacheInvalidator>(), context, Scheduler(jobs), NullLogger<RescanRebuild>.Instance);

    /// <summary>The budget of a job host with 8 cores and 16 GB, with these processing settings (defaults when null).</summary>
    public static HostResourceBudget Budget(ProcessingBudgetSettings? processing = null) =>
        HostResourceBudget.Create(InstanceType.Default, new HostFacts(8, 16L << 30),
            new HostResourceOptions { ProcessingBudget = processing ?? new ProcessingBudgetSettings() },
            new DdbRuntimeOptions(), _ => null);

    /// <summary>A heavy-tool execution context for <paramref name="ddb"/> of org/<paramref name="internalRef"/>.</summary>
    public static Services.HeavyTasks.Adapters.HeavyToolExecutionContext ExecutionContext(Registry.Ports.DroneDB.IDDB ddb,
        string orgSlug = "org", System.Guid internalRef = default, string taskId = "task-1", string? workDir = null,
        IBackgroundJobsProcessor? jobs = null, DdbJobs? builds = null) =>
        new(ddb, new DatasetKey(orgSlug, internalRef == default ? System.Guid.NewGuid() : internalRef),
            NullLogger.Instance, new Services.HeavyTasks.Adapters.TaskRun(taskId, workDir, null!), Scheduler(jobs),
            builds ?? DdbJobs(jobs: jobs));

    /// <summary>
    /// The build scheduler over <paramref name="jobs"/> (loose mocks unless given), libddb's manifest through the
    /// fake's entry types; builds queued without an origin run as <paramref name="userId"/>. A
    /// <paramref name="pending"/> flag that also starts the pending-build retry (the <see cref="BuildPendingService"/>,
    /// as DI wires it) is the retry unless <paramref name="retries"/> is given. The build tasks it looks for are those
    /// of <paramref name="jobIndex"/>, none unless given.
    /// </summary>
    public static BuildScheduler Scheduler(IBackgroundJobsProcessor? jobs = null, IPendingBuildFlag? pending = null,
        IBuildArtifactResolver? artifacts = null, string? userId = null, IPendingBuildRetry? retries = null,
        IJobIndexQuery? jobIndex = null) =>
        new(artifacts ?? TestPorts.Artifacts(),
            jobs ?? Mock.Of<IBackgroundJobsProcessor>(), pending ?? Mock.Of<IPendingBuildFlag>(),
            retries ?? pending as IPendingBuildRetry ?? Mock.Of<IPendingBuildRetry>(),
            Mock.Of<IBuildRequester>(r => r.UserIdAsync() == System.Threading.Tasks.Task.FromResult(userId)),
            jobIndex ?? JobIndexQueryMocks.NoJobs(), NullLogger<BuildScheduler>.Instance);

    /// <summary>
    /// What a task does with the files it wrote (index, queue builds, invalidate the caches), over a loose
    /// cache invalidator unless given.
    /// </summary>
    public static Services.HeavyTasks.TaskFileIndexer FileIndexer(IDatasetCacheInvalidator? caches = null) =>
        new(new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                .AddSingleton(caches ?? Mock.Of<IDatasetCacheInvalidator>())
                .BuildServiceProvider()
                .GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<Services.HeavyTasks.TaskFileIndexer>.Instance);

    /// <summary>The OGC cache generations on a memory cache of their own.</summary>
    public static OgcCacheKeys OgcCacheKeys() => TestCaches.OgcKeys();

    /// <summary>The dataset cache invalidator over <paramref name="cache"/> (OGC keys on a memory cache).</summary>
    public static DatasetCacheInvalidator CacheInvalidator(ICacheManager cache, JobStorage? storage = null) =>
        new(NullLogger<DatasetCacheInvalidator>.Instance, cache, OgcCacheKeys(), storage ?? NewStorage());
}
