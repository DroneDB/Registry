using System.Collections.Generic;
using System.Linq;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Utilities;
using static Registry.Web.Services.Configuration.ConfigurationFields;

namespace Registry.Web.Services.Configuration;

/// <summary>The admin configuration sections of the processing platform, the tool gating, the processing and host budgets.</summary>
public sealed class ProcessingSections : IConfigurationSectionBuilder
{
    private readonly ConfigurationView _view;
    private readonly HostResourceBudget _budget;

    public ProcessingSections(ConfigurationView view, HostResourceBudget budget)
    {
        _view = view;
        _budget = budget;
    }

    public IEnumerable<PlacedSection> Build() =>
    [
        new(ConfigurationSection.ProcessingPlatform, BuildProcessingPlatformSection()),
        new(ConfigurationSection.ToolGating, BuildToolGatingSection()),
        new(ConfigurationSection.ProcessingBudget, BuildProcessingBudgetSection()),
        new(ConfigurationSection.HostBudget, BuildHostBudgetSection())
    ];

    // The token of a node is a secret: the view tells that an entry has one, as it does for every other secret, and never
    // sends it
    private static List<NodeOdxNodeConfig>? WithTokensMasked(List<NodeOdxNodeConfig>? nodes) =>
        nodes?.Select(n => n.WithTokenMasked(SecretPlaceholder)).ToList();

    private ConfigurationSectionDataDto BuildProcessingPlatformSection()
    {
        var pp = _view.ConfiguredOrNull<ProcessingPlatformSettings>();
        // appsettings-default.json has no ProcessingPlatform section: the defaults in effect are the class's (FR-ADM-14)
        var dp = _view.Shipped<ProcessingPlatformSettings>();
        var isActive = pp != null;

        var section = Section("ProcessingPlatform", "Processing Platform",
            "Task substrate settings: concurrency limits, dedup, NodeODX nodes, and bulk download thresholds.",
            [
                NumberField("ArtifactTtlHours", "Artifact TTL (hours)",
                    "Hours before a produced artifact's WorkDir is swept.",
                    pp?.ArtifactTtlHours ?? dp.ArtifactTtlHours,
                    dp.ArtifactTtlHours, unit: "hours"),

                NumberField("MaxConcurrentTasksPerUser", "Max Concurrent Tasks / User",
                    "Maximum concurrent heavy tasks per user.",
                    pp?.MaxConcurrentTasksPerUser ?? dp.MaxConcurrentTasksPerUser,
                    dp.MaxConcurrentTasksPerUser),

                NumberField("MaxQueuedTasksPerUser", "Max Queued Tasks / User",
                    "Maximum queued (pending) heavy tasks per user.",
                    pp?.MaxQueuedTasksPerUser ?? dp.MaxQueuedTasksPerUser,
                    dp.MaxQueuedTasksPerUser),

                NumberField("MaxConcurrentTasksPerOrg", "Max Concurrent Tasks / Org",
                    "Maximum concurrent heavy tasks per organization.",
                    pp?.MaxConcurrentTasksPerOrg ?? dp.MaxConcurrentTasksPerOrg,
                    dp.MaxConcurrentTasksPerOrg),

                NumberField("MaxConcurrentTasksGlobal", "Max Concurrent Tasks (global)",
                    "Hard cap on concurrent heavy tasks across all users.",
                    pp?.MaxConcurrentTasksGlobal ?? dp.MaxConcurrentTasksGlobal,
                    dp.MaxConcurrentTasksGlobal),

                NumberField("MaxEstimatedOutputBytesPerSubmit", "Max Estimated Output / Submit",
                    "Hard cap on estimated output size per task submission.",
                    pp?.MaxEstimatedOutputBytesPerSubmit ?? dp.MaxEstimatedOutputBytesPerSubmit,
                    dp.MaxEstimatedOutputBytesPerSubmit, unit: "bytes"),

                NumberField("MaxArchiveExtractSizeBytes", "Max Archive Extract Size",
                    "Maximum compressed archive size accepted by archive-extract tool. 0 = no limit.",
                    pp?.MaxArchiveExtractSizeBytes ?? dp.MaxArchiveExtractSizeBytes,
                    dp.MaxArchiveExtractSizeBytes, unit: "bytes"),

                NumberField("MaxArchiveEntries", "Max Archive Entries",
                    "Maximum number of files in an archive extracted into a dataset (archive-extract, photogrammetry " +
                    "results, archive URL imports). At least 1.",
                    pp?.MaxArchiveEntries ?? dp.MaxArchiveEntries,
                    dp.MaxArchiveEntries, minValue: 1),

                NumberField("DiskSafetyMarginBytes", "Disk Safety Margin",
                    "Disk head-room kept free during archive extraction. 0 to disable.",
                    pp?.DiskSafetyMarginBytes ?? dp.DiskSafetyMarginBytes,
                    dp.DiskSafetyMarginBytes, unit: "bytes"),

                ArrayField("PhotogrammetryExcludedFolders", "Photogrammetry Excluded Folders",
                    "Folders of a photogrammetry result bundle that are not imported into the dataset (path prefixes, " +
                    "letter case ignored). Not set: entwine_pointcloud/, opensfm/ and odm_meshing/. An empty list imports every file.",
                    [.. (pp ?? dp).PhotogrammetryExcludedFoldersOrDefault()],
                    [.. dp.PhotogrammetryExcludedFoldersOrDefault()]),

                NumberField("DefaultRasterTileSize", "Default Raster Tile Size",
                    "Default tile size in pixels for windowed raster export.",
                    pp?.DefaultRasterTileSize ?? dp.DefaultRasterTileSize,
                    dp.DefaultRasterTileSize, unit: "pixels"),

                NumberField("BulkDownloadAsyncThresholdBytes", "Bulk Download Async Threshold",
                    "Size threshold above which bulk downloads are offloaded to async task.",
                    pp?.BulkDownloadAsyncThresholdBytes ?? dp.BulkDownloadAsyncThresholdBytes,
                    dp.BulkDownloadAsyncThresholdBytes, unit: "bytes"),

                NumberField("MaxConcurrentBulkDownloadsPerUser", "Max Concurrent Bulk Downloads / User",
                    "Maximum active bulk-download tasks per user.",
                    pp?.MaxConcurrentBulkDownloadsPerUser ?? dp.MaxConcurrentBulkDownloadsPerUser,
                    dp.MaxConcurrentBulkDownloadsPerUser),

                BoolField("DedupEnabled", "Dedup Enabled",
                    "Enable task deduplication (prevent duplicate submissions).",
                    pp?.DedupEnabled ?? dp.DedupEnabled,
                    dp.DedupEnabled),

                NumberField("DedupLookbackHours", "Dedup Lookback (hours)",
                    "Time window for deduplication checks.",
                    pp?.DedupLookbackHours ?? dp.DedupLookbackHours,
                    dp.DedupLookbackHours, unit: "hours"),

                NumberField("LogTailMaxLines", "Log Tail Max Lines",
                    "Maximum lines returned by log tail endpoint.",
                    pp?.LogTailMaxLines ?? dp.LogTailMaxLines,
                    dp.LogTailMaxLines),

                NumberField("LogTailMaxBytes", "Log Tail Max Bytes",
                    "Maximum bytes returned by log tail endpoint.",
                    pp?.LogTailMaxBytes ?? dp.LogTailMaxBytes,
                    dp.LogTailMaxBytes, unit: "bytes"),

                NumberField("ProgressUpdateThrottleSeconds", "Progress Update Throttle",
                    "Minimum seconds between progress updates.",
                    pp?.ProgressUpdateThrottleSeconds ?? dp.ProgressUpdateThrottleSeconds,
                    dp.ProgressUpdateThrottleSeconds, unit: "seconds"),

                NumberField("RemoteNodePollIntervalSeconds", "Remote Node Poll Interval",
                    "Poll interval for remote NodeODX nodes.",
                    pp?.RemoteNodePollIntervalSeconds ?? dp.RemoteNodePollIntervalSeconds,
                    dp.RemoteNodePollIntervalSeconds, unit: "seconds"),

                NumberField("RemoteNodePollMaxBackoffSeconds", "Remote Node Max Backoff",
                    "Maximum backoff for remote node polling.",
                    pp?.RemoteNodePollMaxBackoffSeconds ?? dp.RemoteNodePollMaxBackoffSeconds,
                    dp.RemoteNodePollMaxBackoffSeconds, unit: "seconds"),

                NumberField("RemoteNodeRequestTimeoutSeconds", "Remote Node Request Timeout",
                    "HTTP request timeout for remote NodeODX nodes.",
                    pp?.RemoteNodeRequestTimeoutSeconds ?? dp.RemoteNodeRequestTimeoutSeconds,
                    dp.RemoteNodeRequestTimeoutSeconds, unit: "seconds"),

                BoolField("KeepFailedNodeTasks", "Keep Failed Node Tasks",
                    "Keep a failed or cancelled NodeODX task on its node, for debugging. Off: the Registry removes it from the node (its log stays in the task).",
                    pp?.KeepFailedNodeTasks ?? dp.KeepFailedNodeTasks,
                    dp.KeepFailedNodeTasks),

                NumberField("MaxConcurrentUrlImportsPerUser", "Max Concurrent URL Imports / User",
                    "Maximum active import-file (single-file URL import) tasks per user.",
                    pp?.MaxConcurrentUrlImportsPerUser ?? dp.MaxConcurrentUrlImportsPerUser,
                    dp.MaxConcurrentUrlImportsPerUser),

                JsonField("OrgDailyOutputBytes", "Per-Org Daily Output Budget (bytes)",
                    "Per-organization daily output size budget in bytes, keyed by org slug ('default' is the fallback).",
                    (pp ?? dp).OrgDailyOutputBytes, dp.OrgDailyOutputBytes, isSet: pp?.OrgDailyOutputBytes != null),

                JsonField("NodeOdx", "NodeODX Processing Nodes",
                    $"Array of NodeODX processing node configurations. Each entry: {{ {EntryMembers<NodeOdxNodeConfig>()} }}. " +
                    "RequiresUserToken makes the node a shared-token node: one URL for everybody, each user stores their own " +
                    "token (Token must then be empty). PresetId links the node to a preset for the token help link. MaxImages " +
                    "is the image cap for a node whose /info gives none.",
                    WithTokensMasked((pp ?? dp).NodeOdx), WithTokensMasked(dp.NodeOdx), isSet: pp?.NodeOdx != null),

                BoolField("AllowUserNodes", "Allow User Nodes",
                    "Lets organizations add NodeODX nodes of their own and users store their own token for a shared-token " +
                    "node. Off: only the nodes of NodeOdx are used; rows users stored stay unused.",
                    pp?.AllowUserNodes ?? dp.AllowUserNodes, dp.AllowUserNodes),

                ArrayField("AllowedRoles", "User Nodes: Allowed Roles",
                    "Roles that may use user-defined nodes. Empty: every signed-in user. \"admin\" is the system administrator role.",
                    (pp ?? dp).AllowedRoles, dp.AllowedRoles),

                ArrayField("AllowedOrgs", "User Nodes: Allowed Organizations",
                    "Organizations (slugs) where user-defined nodes may be used. Empty: every organization.",
                    (pp ?? dp).AllowedOrgs, dp.AllowedOrgs),

                NumberField("MaxNodesPerOrganization", "Max Nodes / Organization",
                    "Maximum number of nodes one organization may store. At least 1.",
                    pp?.MaxNodesPerOrganization ?? dp.MaxNodesPerOrganization,
                    dp.MaxNodesPerOrganization, minValue: 1),

                BoolField("AllowInsecureNodeUrls", "Allow Insecure Node URLs",
                    "Allow http URLs for the nodes organizations add. The token travels in the URL: without TLS whoever sees " +
                    "the traffic reads it. Off: https only.",
                    pp?.AllowInsecureNodeUrls ?? dp.AllowInsecureNodeUrls, dp.AllowInsecureNodeUrls),

                BoolField("AllowPrivateNetworkNodes", "Allow Private Network Nodes",
                    "Allow user-defined nodes on private, loopback and link-local addresses (a node on the LAN of the server). " +
                    "Off: public addresses only. The cloud metadata address stays blocked unless SsrfAllowedHosts lists it.",
                    pp?.AllowPrivateNetworkNodes ?? dp.AllowPrivateNetworkNodes, dp.AllowPrivateNetworkNodes),

                ArrayField("SsrfAllowedHosts", "User Nodes: Private Hosts Allowed",
                    "Hosts of user-defined nodes that may resolve to a private address while AllowPrivateNetworkNodes is off " +
                    "(whole host, letter case ignored). Separate from the import's list of the same name.",
                    (pp ?? dp).SsrfAllowedHosts, dp.SsrfAllowedHosts),

                ArrayField("NodeAllowedHosts", "User Nodes: Allowed Hosts",
                    "When not empty, the only hosts (names or addresses, no port) an organization's node may use, compared as " +
                    "a whole and without regard to letter case. The nodes of NodeOdx are not subject to it.",
                    (pp ?? dp).NodeAllowedHosts, dp.NodeAllowedHosts),

                NumberField("NodeProbeMinIntervalSeconds", "Node Probe Interval",
                    "Shortest time between two probes of a node (a save with a new URL or token, a test) by the same user at " +
                    "the same host. At least 1.",
                    pp?.NodeProbeMinIntervalSeconds ?? dp.NodeProbeMinIntervalSeconds,
                    dp.NodeProbeMinIntervalSeconds, minValue: 1, unit: "seconds"),

                BoolField("DisableBuiltInPresets", "Disable Built-in Node Presets",
                    "Take the node presets the code ships (webodm-lightning) out of the list a node is added from, and refuse " +
                    "a new node that names one. Nodes already stored keep working.",
                    pp?.DisableBuiltInPresets ?? dp.DisableBuiltInPresets, dp.DisableBuiltInPresets),

                NullableNumberField("MaxConcurrentTasksOnUserDefinedNodes", "Max Concurrent Tasks / User on User Nodes",
                    "Maximum active tasks of one user on user-defined nodes (an organization's node or a shared-token node). " +
                    "Not set: the limit of Max Concurrent Tasks / User. At least 1 when set.",
                    pp?.MaxConcurrentTasksOnUserDefinedNodes ?? dp.MaxConcurrentTasksOnUserDefinedNodes,
                    dp.MaxConcurrentTasksOnUserDefinedNodes, minValue: 1)
            ]);

        section.IsActive = isActive;
        return section;
    }

    private ConfigurationSectionDataDto BuildToolGatingSection()
    {
        var platform = _view.ConfiguredOrNull<ProcessingPlatformSettings>();
        var pp = platform;
        var isActive = pp?.Tools is { Count: > 0 };

        // Section name is "ProcessingPlatform" so the client merges the generated JSON
        // under the same AppSettings:ProcessingPlatform node as the main section.
        var section = Section("ProcessingPlatform", "Tool Gating",
            "Per-tool feature gating: hide or disable specific heavy tools, and restrict them by role or organization.",
            [
                JsonField("Tools", "Tool Gating Config",
                    "JSON object keyed by tool id (e.g. \"photogrammetry\"). Each entry accepts: " +
                    $"{EntryMembers<HeavyToolConfig>()}. " +
                    "Omit a tool to use the default (Enabled, no restrictions).",
                    isActive ? pp!.Tools : null,
                    null)
            ]);

        section.IsActive = isActive;
        return section;
    }

    private ConfigurationSectionDataDto BuildProcessingBudgetSection()
    {
        var host = _view.Configured<HostResourceOptions>().WithDefaults();
        var hostDefault = _view.Shipped<HostResourceOptions>().WithDefaults();
        var pb = host.ProcessingBudget;
        var db = hostDefault.ProcessingBudget;
        // A job host shows its own budget; the web server shows a processing node's on this machine
        var effective = (_budget.Processing ?? _budget.For(InstanceType.ProcessingNode).Processing)!;

        return Section("ProcessingBudget", "Processing Budget",
            $"Background job concurrency and per-build native limits. 0 = derived from the host. Effective: {effective}.",
            [
                NumberField("HeavyWorkers", "Heavy Workers",
                    $"Concurrent jobs that run native builds (\"builds\" queue). Effective: {effective.HeavyWorkers}.",
                    pb.HeavyWorkers, db.HeavyWorkers, minValue: 0),

                NumberField("LightWorkers", "Light Workers",
                    $"Concurrent other jobs (\"tasks\" and \"default\" queues). Effective: {effective.LightWorkers}.",
                    pb.LightWorkers, db.LightWorkers, minValue: 0),

                NumberField("BuildThreads", "Build Threads",
                    $"Threads per native build (DDB_BUILD_THREADS). Effective: {effective.BuildThreads}.",
                    pb.BuildThreads, db.BuildThreads, minValue: 0),

                NumberField("BackgroundRebuildThreads", "Background Rebuild Threads",
                    "Threads of the background rebuild of entries built with an older layout (\"rebuilds\" queue, " +
                    $"one build at a time; 0 = {ProcessingBudget.DefaultBackgroundRebuildThreads}). Effective: {effective.BackgroundRebuildThreads}.",
                    pb.BackgroundRebuildThreads, db.BackgroundRebuildThreads, minValue: 0,
                    maxValue: ProcessingBudget.MaxBackgroundRebuildThreads),

                NumberField("BuildCacheMb", "Build Cache",
                    $"GDAL block cache during a raster build (DDB_COG_CACHE_MB). Effective: {effective.BuildCacheMb} MB.",
                    pb.BuildCacheMb, db.BuildCacheMb, minValue: 0, unit: "MB"),

                NumberField("BuildWarpMemoryMb", "Build Warp Memory",
                    $"GDAL warp memory during a raster build (DDB_WARP_MEMORY_MB). Effective: {effective.BuildWarpMemoryMb} MB.",
                    pb.BuildWarpMemoryMb, db.BuildWarpMemoryMb, minValue: 0, unit: "MB")
            ]);
    }

    private ConfigurationSectionDataDto BuildHostBudgetSection()
    {
        var host = _view.Configured<HostResourceOptions>().WithDefaults();
        var hostDefault = _view.Shipped<HostResourceOptions>().WithDefaults();
        var hb = host.HostBudget;
        var db = hostDefault.HostBudget;

        return Section("HostBudget", "Host Budget",
            "The machine and the Registry processes that share it: each process takes its weight's share of " +
            "the cores and memory (processing budget, render lanes, libddb's CPU pool). " +
            (_budget.Declared ? $"This process: {_budget}." : "Not declared: each process plans the whole machine."),
            [
                NumberField("Cores", "Cores", "Logical processors of the machine; 0 = what each process sees.",
                    hb.Cores, db.Cores, minValue: 0),
                NumberField("MemoryMb", "Memory", "Memory of the machine; 0 = what each process sees.",
                    hb.MemoryMb, db.MemoryMb, minValue: 0, unit: "MB"),
                NumberField("WebServers", "Web Servers", "Web server processes on the machine.",
                    hb.WebServers, db.WebServers, minValue: 0),
                NumberField("ProcessingNodes", "Processing Nodes", "Processing node processes on the machine.",
                    hb.ProcessingNodes, db.ProcessingNodes, minValue: 0),
                NumberField("ThumbnailGenerators", "Thumbnail Generators",
                    "Thumbnail generator processes on the machine.",
                    hb.ThumbnailGenerators, db.ThumbnailGenerators, minValue: 0),
                NumberField("IoThreads", "I/O Threads",
                    "Disk-bound threads for the whole machine, split like the cores; 0 = libddb's default per process.",
                    hb.IoThreads, db.IoThreads, minValue: 0)
            ]);
    }
}
