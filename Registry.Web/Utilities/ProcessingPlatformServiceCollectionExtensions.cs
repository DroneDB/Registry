using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Hosting;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Photogrammetry;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Processing;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities;

/// <summary>
/// DI registration for the Processing Platform task substrate (Layer 1).
/// <see cref="AddProcessingPlatform"/> registers what executes tasks (native tool catalog,
/// in-memory registry, system task submitter, Hangfire job wrapper) for every job-executing
/// host; <see cref="AddProcessingPlatformSubmission"/> adds the caller-facing submission side
/// (gating, quota guard, runner) for the web host only.
/// </summary>
public static class ProcessingPlatformServiceCollectionExtensions
{
    /// <summary>
    /// Registers the task execution substrate. Call this from both the web host and the
    /// processing-node host so native tools (e.g. <c>build</c>) can execute.
    /// </summary>
    public static IServiceCollection AddProcessingPlatform(this IServiceCollection services)
    {
        // ZIP archive builder shared by the legacy download streaming path and the
        // bulk-download heavy tool. Must be registered here so both the web host and
        // the processing-node host get the dependency (BulkDownloadTool ctor requires it).
        services.AddSingleton<DatasetIndexCopier>();
        services.AddSingleton<IZipArchiveBuilder, ZipArchiveBuilder>();

        // NodeODX (OpenDroneMap) integration: config-based node registry + HTTP client.
        services.AddSingleton<NodeOdxNodeRegistry>();
        services.AddSingleton<INodeOdxClient, NodeOdxClient>();
        services.AddSingleton<NodeOdxTaskRunner>();

        // The nodes users add: their URL rules, the encryption of their tokens (on the key ring both hosts share, which
        // AddImportSources registers), the capability probe, and the guarded client every request to them goes through
        // (registered with the plain client of the configured nodes: neither logs the URLs, which carry the token)
        services.AddSingleton<NodeUrlPolicy>();
        services.AddSingleton<INodeCredentialProtector, NodeCredentialProtector>();
        services.AddSingleton<NodeCapabilityProbe>();
        services.AddNodeHttpClients();

        // Which node an id names for an organization, wherever a task is validated or run: the feature switch and the
        // organization allow-list (which need no user), the rows of the organizations' own nodes, and the resolver over
        // them and the configured nodes. The roles of a user are checked on the web host only (UserNodeAccess)
        services.AddSingleton<UserNodeAvailability>();
        services.AddScoped<OrganizationNodeStore>();
        services.AddScoped<UserNodeCredentialStore>();
        services.AddScoped<ProcessingNodeResolver>();
        services.AddScoped<NodeVerificationWriter>();

        // Archive extraction backend (SharpCompress) for the archive-extract tool.
        services.AddSingleton<Ports.Archives.IArchiveExtractor,
            Adapters.Archives.SharpCompressArchiveExtractor>();

        // Focused dataset cache invalidation (extracted from IObjectsManager) so heavy tools
        // can clear dataset caches on hosts without the full object-management stack.
        services.AddSingleton<IDatasetCacheInvalidator, DatasetCacheInvalidator>();

        // What a task does with the files it wrote: index, queue their builds, invalidate the caches
        services.AddSingleton<TaskFileIndexer>();

        // What the processing engine makes of the files of a photogrammetry source, and the one listing of its files
        services.AddSingleton<IPhotogrammetryEngine, NodeOdxPhotogrammetryEngine>();
        services.AddSingleton<PhotogrammetrySourceResolver>();

        // The extraction of a photogrammetry result bundle into its dataset (the last step of the photogrammetry tool)
        services.AddSingleton<PhotogrammetryResultsImport>();

        // What a rescan rebuilds, shared by the rescan tools and the rescan endpoint.
        services.AddScoped<RescanRebuild>();

        // The rescan every rescan tool runs: rescan, log, rebuild what changed
        services.AddSingleton<RescanExecution>();

        // The export size limit of the raster-export submit: the check of the direct export (FR-RAS-16, D-023)
        services.AddSingleton<IRasterExportSizeCheck, Services.Objects.RasterExportSizeCheck>();

        // Native tools (Sprint 1). Adding a new native tool = one line here.
        services.AddSingleton<IHeavyTool, BuildTool>();
        services.AddSingleton<IHeavyTool, RasterExportTool>();
        services.AddSingleton<IHeavyTool, RasterContoursTool>();
        services.AddSingleton<IHeavyTool, PhotogrammetryTool>();
        services.AddSingleton<IHeavyTool, BulkDownloadTool>();
        services.AddSingleton<IHeavyTool, MergeMultispectralTool>();
        services.AddSingleton<IHeavyTool, AlignRasterTool>();
        services.AddSingleton<IHeavyTool, MaskBordersTool>();
        services.AddSingleton<IHeavyTool, SetRasterCrsTool>();
        services.AddSingleton<IHeavyTool, RescanIndexTool>();
        services.AddSingleton<IHeavyTool, RescanEntriesTool>();
        services.AddSingleton<IHeavyTool, ArchiveExtractTool>();
        services.AddSingleton<IHeavyTool, SplatTrainingExportTool>();
        services.AddSingleton<IHeavyTool, SplatSpzExportTool>();
        services.AddSingleton<IHeavyTool, PointCloudClipExportTool>();
        services.AddSingleton<IHeavyTool, PointCloudClipTool>();

        // Catalog is immutable for the process lifetime.
        services.AddSingleton<IHeavyToolRegistry, HeavyToolRegistry>();

        // System-initiated submissions (no caller), e.g. the rescan job on the default queue.
        services.AddScoped<ISystemTaskSubmitter, SystemTaskSubmitter>();

        // The work folder of a task that produces an artifact
        services.AddSingleton<TaskWorkDirectories>();

        // Hangfire activates the wrapper from DI on the worker host; a run resolves what it keeps from its own scope.
        services.AddScoped<HeavyTaskJobWrapper>();
        services.AddScoped<HeavyTaskRecords>();
        services.AddScoped<HeavyTaskDatasetServices>();

        // The write record of a task and its one rollback (FR-XC-27, D-045), wherever a task runs or is cancelled: the
        // delayed system delete of a dataset a rolled-back task created, the removal it shares with the user delete,
        // and the startup sweep that finishes the rollbacks a stop interrupted (before the job servers start)
        services.AddScoped<ITaskWriteRecordStore, TaskWriteRecordStore>();
        services.AddScoped<ITaskRollback, TaskRollback>();
        services.AddScoped<TaskEntryChanges>();
        services.AddScoped<CreatedDatasetRollbackJob>();
        services.AddScoped<DatasetRemoval>();
        // The one stop of a task (the user cancel, the dataset delete and its cleanup), the datasets a task imports or
        // rescans (busy until it ends), and the worker mark that keeps the folder of a deleted dataset until its worker
        // has stopped (the live job servers tell a running worker from one that crashed)
        services.AddScoped<TaskCanceller>();
        services.AddScoped<IDatasetActivity, DatasetActivity>();
        services.AddScoped<TaskWorkerMarker>();
        services.AddJobsMonitor();
        services.AddScoped<ILiveJobServers, HangfireLiveJobServers>();
        // The system creation of the dataset a task makes for its results (photogrammetry, D-031)
        services.AddScoped<DatasetCreation>();
        services.AddScoped<ResultsDatasetServices>();
        services.AddScoped<IDatasetListingInvalidator, DatasetListingInvalidator>();
        services.AddStartupTask<TaskRollbackStartupTask>();

        return services;
    }

    /// <summary>
    /// Registers the caller-facing task submission services. Web host only: they depend on the
    /// request user (<see cref="IAuthManager"/>), which the processing node
    /// does not register, so the node container must not hold them (the DI validation tests check it).
    /// </summary>
    public static IServiceCollection AddProcessingPlatformSubmission(this IServiceCollection services)
    {
        // Feature gating: Scoped because it resolves the current caller via IAuthManager.
        services.AddScoped<IHeavyToolGating, HeavyToolGating>();

        // Whether the nodes users add are on for the current user (the switch, the organization list and the roles)
        services.AddScoped<UserNodeAccess>();

        // Per-request orchestration.
        services.AddScoped<HeavyTaskQuota>();
        services.AddScoped<IHeavyTaskRunner, HeavyTaskRunner>();
        services.AddScoped<HeavyTaskDedup>();
        services.AddScoped<HeavyTaskAdmissionChecks>();
        services.AddScoped<HeavyTaskSubmitLock>();
        services.AddScoped<CurrentUserTaskSubmitter>();

        return services;
    }

    /// <summary>
    /// The two named clients of the nodes. The client of the nodes users add has a handler (<see cref="UserNodeHttpHandler"/>)
    /// that dials only the addresses the policy of the user-defined nodes allows and follows no redirect itself
    /// (<see cref="NodeOdxClient"/> follows the ones it allows); the client of the nodes the operator configured is the plain
    /// one. Neither has the log the client factory writes for each request: the token of a node travels in the query of the
    /// URL, and that log writes the URL with its query as soon as the runtime's redaction of it is turned off.
    /// </summary>
    private static IServiceCollection AddNodeHttpClients(this IServiceCollection services)
    {
        services.AddTransient<UserNodeHttpHandler>();
        services.AddHttpClient(NodeOdxClient.GuardedHttpClientName).ConfigurePrimaryHttpMessageHandler<UserNodeHttpHandler>()
            .RemoveAllLoggers();
        services.AddHttpClient(NodeOdxClient.PlainHttpClientName).RemoveAllLoggers();
        return services;
    }
}
