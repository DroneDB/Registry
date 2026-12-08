using System.Collections.Generic;

namespace Registry.Web.Models.Configuration;

/// <summary>
/// Processing Platform (Layer 1 - Task substrate) configuration.
/// Bound from the <c>AppSettings:ProcessingPlatform</c> section.
/// </summary>
public class ProcessingPlatformSettings
{
    /// <summary>Hours before a produced artifact's WorkDir is swept. Default 24.</summary>
    public int ArtifactTtlHours { get; set; } = 24;

    /// <summary>
    /// How many tasks of one user hold a slot at once (created, being published, enqueued, scheduled or running; a
    /// build, or a job of the system, takes none). A task submitted when the user holds all of them is accepted, waits in the
    /// <c>Waiting</c> state and starts when another task of the user ends, the oldest waiting first. It is counted by
    /// <see cref="MaxQueuedTasksPerUser"/> and by the limits of the organization and of the server as any unfinished
    /// task is. At least 1. Default 3.
    /// </summary>
    public int MaxConcurrentTasksPerUser { get; set; } = 3;

    /// <summary>
    /// How many unfinished tasks a user may have, the waiting ones included: the task submitted over it is refused.
    /// Default 20.
    /// </summary>
    public int MaxQueuedTasksPerUser { get; set; } = 20;

    /// <summary>How many unfinished tasks (the waiting ones included) the organization may have at once. Default 10.</summary>
    public int MaxConcurrentTasksPerOrg { get; set; } = 10;

    /// <summary>How many unfinished tasks (the waiting ones included) the server may have at once. Default 32.</summary>
    public int MaxConcurrentTasksGlobal { get; set; } = 32;

    /// <summary>Hard cap on estimated output size per submit (bytes). Default 20 GiB.</summary>
    public long MaxEstimatedOutputBytesPerSubmit { get; set; } = 21474836480;

    /// <summary>
    /// Hard cap on the compressed size (bytes) of an archive accepted by the
    /// <c>archive-extract</c> tool. Submissions for larger archives are rejected
    /// with an "archive too large" message. Default 5 GiB.
    /// </summary>
    public long MaxArchiveExtractSizeBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// Hard cap on the number of file entries of an archive that is extracted into a dataset (the <c>archive-extract</c>
    /// tool, a photogrammetry result, an archive URL import), the entries skipped or excluded included: each one costs a
    /// temporary file, a record of the task's writes and an index entry, which the byte caps do not bound (an archive of
    /// many empty files). An archive with more is refused before its first entry when the count is known without
    /// decompressing (zip, rar, 7z, tar), else when the extraction reaches the entry over it, and nothing is left of it.
    /// At least 1. Default 100000.
    /// </summary>
    public int MaxArchiveEntries { get; set; } = 100_000;

    /// <summary>
    /// Disk head-room (bytes) kept free on the dataset volume while extracting an archive or importing
    /// a dataset. The streaming guard aborts (and rolls back) before the projected size would eat into
    /// this margin, so a decompression bomb cannot fill the volume. Set to <c>0</c> to disable the
    /// secondary disk-space guard (the uncompressed-size cap still applies). Default 256 MiB.
    /// </summary>
    public long DiskSafetyMarginBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// The folders of a photogrammetry result bundle that are not imported into the dataset (FR-PRC-41): path prefixes
    /// relative to the bundle, compared without regard to letter case. They are internal files of ODX: the chunks of the
    /// EPT point cloud (hundreds of files that show as separate point clouds with blank tiles; the Hub builds its own COPC
    /// from the georeferenced model) and the intermediate products of the reconstruction. The entries are skipped with the
    /// reason "excluded" and counted in the task log. Not set (null): <see cref="DefaultPhotogrammetryExcludedFolders"/>
    /// (<c>entwine_pointcloud/</c>, <c>opensfm/</c> and <c>odm_meshing/</c>); an empty list imports every file; a list
    /// excludes only its folders. The default is not an initial value of the array: the configuration binder appends the
    /// configured items to it, and an empty configured list would leave it as it is.
    /// </summary>
    public string[]? PhotogrammetryExcludedFolders { get; set; }

    /// <summary>The folders <see cref="PhotogrammetryExcludedFolders"/> excludes when it is not set.</summary>
    public static readonly IReadOnlyList<string> DefaultPhotogrammetryExcludedFolders =
        ["entwine_pointcloud/", "opensfm/", "odm_meshing/"];

    /// <summary>The folders the photogrammetry results import skips: <see cref="PhotogrammetryExcludedFolders"/>, or the
    /// defaults when it is not set (a method: neither bound nor serialized as a setting).</summary>
    public IReadOnlyList<string> PhotogrammetryExcludedFoldersOrDefault() =>
        PhotogrammetryExcludedFolders ?? DefaultPhotogrammetryExcludedFolders;

    /// <summary>Per-org daily output budget in bytes, keyed by org slug ("default" fallback).</summary>
    public Dictionary<string, long> OrgDailyOutputBytes { get; set; } = new()
    {
        ["default"] = 107374182400
    };

    /// <summary>Default tile size (pixels) for windowed raster export. Default 512.</summary>
    public int DefaultRasterTileSize { get; set; } = 512;

    /// <summary>
    /// Size threshold (bytes) above which an authenticated bulk download is offloaded
    /// to the asynchronous <c>bulk-download</c> task instead of being streamed directly.
    /// Whole-dataset downloads always use the async path. Default 500 MB.
    /// </summary>
    public long BulkDownloadAsyncThresholdBytes { get; set; } = 524_288_000;

    /// <summary>
    /// Maximum number of active (queued + running) <c>bulk-download</c> tasks allowed
    /// per user at any one time. Prevents a user from queuing multiple simultaneous
    /// ZIP compressions and overloading the server disk/CPU. Default 1.
    /// </summary>
    public int MaxConcurrentBulkDownloadsPerUser { get; set; } = 1;

    /// <summary>
    /// Maximum number of active (queued + running) <c>import-file</c> tasks (single-file URL
    /// imports) allowed per user at any one time. Bounds the number of concurrent server-side
    /// downloads a single user can trigger. Default 2.
    /// </summary>
    public int MaxConcurrentUrlImportsPerUser { get; set; } = 2;

    public bool DedupEnabled { get; set; } = true;
    public int DedupLookbackHours { get; set; } = 24;

    public int LogTailMaxLines { get; set; } = 200;
    public int LogTailMaxBytes { get; set; } = 32768;
    public int ProgressUpdateThrottleSeconds { get; set; } = 2;

    public int RemoteNodePollIntervalSeconds { get; set; } = 2;
    public int RemoteNodePollMaxBackoffSeconds { get; set; } = 30;
    public int RemoteNodeRequestTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Keeps a failed or cancelled NodeODX task on its node, for an operator who debugs it there. Default false: the
    /// Registry removes the task from the node, as it does for a succeeded one, after it copied the output to the task log.
    /// </summary>
    public bool KeepFailedNodeTasks { get; set; }

    /// <summary>
    /// NodeODX processing nodes available for the <c>photogrammetry</c> tool.
    /// Config-based registry (no DB table) for the reduced-scope integration.
    /// </summary>
    public List<NodeOdxNodeConfig> NodeOdx { get; set; } = [];

    /// <summary>
    /// Per-tool feature gating. Key = tool id (e.g. "build", "photogrammetry").
    /// Tools not listed here use the defaults (Enabled, no role/org restriction).
    /// </summary>
    public Dictionary<string, HeavyToolConfig> Tools { get; set; } = new();
}

/// <summary>
/// A single NodeODX endpoint (OpenDroneMap processing node) usable by the
/// <c>photogrammetry</c> heavy tool.
/// </summary>
public class NodeOdxNodeConfig
{
    /// <summary>Stable identifier used to target this node from a submit request.</summary>
    public string Id { get; set; } = "default";

    /// <summary>Base URL of the NodeODX instance, e.g. <c>http://localhost:3000</c>.</summary>
    public string Url { get; set; } = "";

    /// <summary>Optional NodeODX access token (passed as the <c>token</c> query param).</summary>
    public string? Token { get; set; }

    /// <summary>Optional human-readable title.</summary>
    public string? Title { get; set; }
}

