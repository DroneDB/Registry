using System;
using System.ComponentModel.DataAnnotations;

namespace Registry.Web.Data.Models;

/// <summary>
/// EF entity for Hangfire job index tracking (state, timestamps, tool info).
/// </summary>
public class JobIndex : IDatasetSlugKeyed
{
    /// <summary>Hangfire job identifier (primary key).</summary>
    [Key]
    public string JobId { get; set; } = null!; // PK (string)

    /// <summary>Organization slug this job belongs to.</summary>
    public string OrgSlug { get; set; } = null!;

    /// <summary>Dataset slug this job belongs to.</summary>
    public string DsSlug { get; set; } = null!;

    /// <summary>Content hash of the entry being processed.</summary>
    public string? Hash { get; set; }

    /// <summary>File path within the dataset.</summary>
    public string? Path { get; set; }

    /// <summary>User ID of the user who triggered the job.</summary>
    public string? UserId { get; set; }

    /// <summary>Hangfire queue name.</summary>
    public string? Queue { get; set; }

    /// <summary>Job creation timestamp (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Timestamp of the last state transition (UTC).</summary>
    public DateTime? LastStateChangeUtc { get; set; }

    /// <summary>Current Hangfire state (Created, Processing, Succeeded, Failed, Deleted).</summary>
    public string CurrentState { get; set; } = "Created";

    /// <summary>Human-readable method display name for the job.</summary>
    public string? MethodDisplay { get; set; }

    /// <summary>Timestamp when the job started processing (UTC).</summary>
    public DateTime? ProcessingAtUtc { get; set; }

    /// <summary>Timestamp when the job succeeded (UTC).</summary>
    public DateTime? SucceededAtUtc { get; set; }

    /// <summary>Timestamp when the job failed (UTC).</summary>
    public DateTime? FailedAtUtc { get; set; }

    /// <summary>Timestamp when the job was deleted (UTC).</summary>
    public DateTime? DeletedAtUtc { get; set; }

    /// <summary>Timestamp when the job was scheduled (UTC).</summary>
    public DateTime? ScheduledAtUtc { get; set; }

    /// <summary>
    /// How many times the task started: a new row has 0 and each change into <c>Processing</c> adds 1. A run that takes
    /// the place of a lost one adds nothing, and a manual retry keeps the count. Null for a row stored before the count
    /// was kept: nobody knows how often it started, so it stays null.
    /// </summary>
    public int? AttemptCount { get; set; }

    // --- Processing Platform (Layer 1 - Task substrate) extensions ---

    /// <summary>Tool identifier (kebab-case). Backfilled to 'build' for legacy rows.</summary>
    public string ToolId { get; set; } = "build";

    /// <summary>Pinned tool version.</summary>
    public string ToolVersion { get; set; } = "1";

    /// <summary>Progress in 0..100, or null for indeterminate.</summary>
    public int? ProgressPercent { get; set; }

    /// <summary>Short current-phase message.</summary>
    public string? PhaseMessage { get; set; }

    /// <summary>Size of the produced artifact in bytes.</summary>
    public long? ArtifactSizeBytes { get; set; }

    /// <summary>SHA-256 of the produced artifact, for ETag and dedup.</summary>
    public string? ArtifactSha256 { get; set; }

    /// <summary>Exception type name when the task failed.</summary>
    public string? ErrorType { get; set; }

    /// <summary>User-readable message of the task error, without server paths (FR-XC-06).</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Deduplication hash: sha256(toolId || version || entryHash || canonicalJson(params)).</summary>
    public string? RequestHash { get; set; }

    /// <summary>Parent job id for workflow children and continuation chains.</summary>
    public string? ParentJobId { get; set; }

    /// <summary>Workflow execution id for UI grouping.</summary>
    public string? WorkflowExecutionId { get; set; }

    /// <summary>Ring buffer JSON of the last ~100 truncated log lines.</summary>
    public string? LogTailJson { get; set; }

    /// <summary>Timestamp of the last progress update, for ETag on status.</summary>
    public DateTime? ProgressUpdatedAtUtc { get; set; }

    // --- Task record (UX audit) extensions ---

    /// <summary>JSON array of the dataset paths the task outputs, from the tool's OutputPaths (D-024).</summary>
    public string? OutputPathsJson { get; set; }

    /// <summary>Label of the task target shown in the task list (D-024).</summary>
    public string? TargetLabel { get; set; }

    /// <summary>True while a processing-node task waits for its node to start it (D-024, FR-PRC-37).</summary>
    public bool WaitingForNode { get; set; }

    /// <summary>User ID of the user who cancelled the task; set only by CancelAsync (D-038).</summary>
    public string? CancelledBy { get; set; }

    /// <summary>JSON write record: the dataset the task created and the paths it wrote, for rollback (D-045, FR-XC-27).</summary>
    public string? WriteRecordJson { get; set; }

    /// <summary>
    /// The id of the Hangfire server whose worker runs the task now; null when no worker runs it. The cleanup of a deleted
    /// dataset keeps the folder while a row of the dataset names a live server: that worker may still write there.
    /// </summary>
    public string? WorkerServerId { get; set; }

    // --- The node a processing-node task runs on, as it was when the task was submitted (all null for other tasks) ---

    /// <summary>
    /// The id of the node the task was submitted to (a configuration node's id, a shared-token node's id, or an
    /// organization node's <c>o_</c> id). The record of a task outlives its node: this and the columns below are copies.
    /// </summary>
    public string? NodeId { get; set; }

    /// <summary>Where the node came from: <c>config</c>, <c>shared</c> or <c>org</c>.</summary>
    public string? NodeSource { get; set; }

    /// <summary>The title of the node at submit, cut to 100 characters.</summary>
    public string? NodeLabel { get; set; }

    /// <summary>The host of an organization's node (<c>host</c> or <c>host:port</c>, nothing else of its URL); null for the others.</summary>
    public string? NodeHost { get; set; }
}
