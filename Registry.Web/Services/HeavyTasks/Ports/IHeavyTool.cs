using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks.Models;

namespace Registry.Web.Services.HeavyTasks.Ports;

/// <summary>
/// Contract for a heavy (long-running, asynchronous) tool tracked in the
/// Processing Platform task substrate. Implementations must be stateless,
/// HTTP-context free, and cooperatively cancellable.
/// </summary>
public interface IHeavyTool
{
    /// <summary>Stable kebab-case identifier (e.g. "build", "raster-export").</summary>
    string Id { get; }

    /// <summary>Pinned tool version ("1", "2", ...).</summary>
    string Version { get; }

    /// <summary>Human-readable title.</summary>
    string Title { get; }

    /// <summary>Access level required on the target dataset.</summary>
    HeavyToolPermission RequiredAccess { get; }

    /// <summary>
    /// The row of the permission matrix that a submit of the tool is, when the tool is the surface of a guarded action
    /// (an import from a URL is <see cref="PermissionMatrix.EntryUpload"/>): the submit takes its capability from the row,
    /// which grants what <see cref="RequiredAccess"/> says. Null for a tool that is no action of the matrix, whose submit
    /// asks <see cref="RequiredAccess"/>.
    /// </summary>
    PermissionAction? SubmitAction => null;

    /// <summary>Whether the tool produces a downloadable artifact.</summary>
    bool ProducesArtifact { get; }

    /// <summary>
    /// Whether the tool runs a native build or raster processing inline (GDAL warps, COG/COPC
    /// builds). Such jobs run on the "builds" queue, whose worker count bounds concurrent
    /// builds. Tools that only enqueue build jobs keep the default.
    /// </summary>
    bool RunsNativeBuild => false;

    /// <summary>
    /// Whether the tool adds files to a dataset (FR-XC-26): photogrammetry, the imports, archive extract, Merge, Align and
    /// Mask. Such a tool records what it creates in the task's write record
    /// (<see cref="Models.IHeavyToolExecutionContext.WriteRecord"/>), and a cancelled, failed or lost task deletes it
    /// (FR-XC-27, D-045). False by default.
    /// </summary>
    bool AddsDatasetFiles => false;

    /// <summary>
    /// Whether the tool marks the commit of its task itself, in the task's write record, the moment its result is
    /// published (a rescan, once its scan has changed the index): a cancel after the mark is refused, and a cancel before
    /// it refuses the mark, so the task stops there. False by default.
    /// </summary>
    bool CommitsItsResult => false;

    /// <summary>
    /// Whether a run of the task that starts again after the commit repeats all its work and reopens the write record (a
    /// rescan scans again, commits again and queues its rebuilds again): a task of the tool that failed after its commit
    /// may then be retried, as the automatic retry and the run after a stopped server run it again. A tool whose commit
    /// publishes files or deletes its sources does not: its output is kept and its sources may be gone, so its task is
    /// never retried after its commit. Only a tool that <see cref="CommitsItsResult"/> can. False by default.
    /// </summary>
    bool RunsAgainAfterItsCommit => false;

    /// <summary>
    /// Whether the task of the tool has a write record from the moment it is queued: a tool that adds dataset files
    /// (<see cref="AddsDatasetFiles"/>) or commits its result (<see cref="CommitsItsResult"/>). A cancel then always
    /// finds the record and is recorded in it, and the end of a cancelled or failed task closes it.
    /// </summary>
    bool HasWriteRecord => AddsDatasetFiles || CommitsItsResult;

    /// <summary>
    /// The organization whose owner's storage quota the task's new files count against (FR-XC-26, D-039): the request's
    /// organization, except for a tool that writes into another one (photogrammetry into a new dataset of another
    /// organization). Asked only of a tool with <see cref="AddsDatasetFiles"/>, after a successful
    /// <see cref="ValidateAsync"/>.
    /// </summary>
    /// <returns>The organization slug; the request's one by default.</returns>
    string StorageOrganization(HeavyToolRequest request) => request.OrgSlug;

    /// <summary>
    /// Default file extension (without the leading dot) of the produced artifact, or
    /// null when the tool produces none. Authoritative source for client result naming.
    /// </summary>
    string? ResultExtension => null;

    /// <summary>JSON Schema (2020-12) describing the tool's input parameters.</summary>
    JsonDocument InputSchema { get; }

    /// <summary>
    /// The dataset files the task reads, normalized (FR-XC-25). <see cref="Adapters.HeavyTaskRunner"/> refuses an output that
    /// is one of them. Invalid parameters may throw a 400 (the runner also asks before <see cref="ValidateAsync"/>).
    /// </summary>
    /// <returns>The input paths; empty by default.</returns>
    IReadOnlyList<string> InputPaths(HeavyToolRequest request) => [];

    /// <summary>
    /// The dataset files the task deletes after it commits its output (FR-XC-27, FR-PRC-02: Merge with "Delete source
    /// files", archive extract with "Delete archive"), normalized: a task that a restart lost after its commit does not
    /// run again, and its error names those that remain. Invalid parameters may throw.
    /// </summary>
    /// <returns>The sources deleted after the commit; empty by default.</returns>
    IReadOnlyList<string> SourcesDeletedAfterCommit(HeavyToolRequest request) => [];

    /// <summary>
    /// The dataset files the task writes, normalized; compared as whole paths without regard to case (FR-XC-25, D-013, D-040): the task record
    /// stores them, and a submit whose output an active task of the dataset writes is refused. A tool whose output is
    /// a whole folder or the dataset declares none. Invalid parameters may throw a 400.
    /// </summary>
    /// <returns>The output paths; empty by default.</returns>
    IReadOnlyList<string> OutputPaths(HeavyToolRequest request) => [];

    /// <summary>
    /// The label of the task's target files, shown in the task lists (FR-XC-25, FR-PRC-22), stored in the task record. Asked after a
    /// successful <see cref="ValidateAsync"/>.
    /// </summary>
    /// <returns>The label, or null (none) by default.</returns>
    string? Label(HeavyToolRequest request) => null;

    /// <summary>
    /// Prepares the request of a submit (and of the retry of a task): called by <see cref="Adapters.HeavyTaskRunner"/>
    /// before anything is checked or hashed, so what it returns is the request that is validated, deduplicated, stored with
    /// the task and run. A tool whose request names something the server decides (the node photogrammetry runs on) writes
    /// the decision into the parameters here, so that the worker and a retry never decide again, and tells what to keep of
    /// it in the task's record. It refuses the request it cannot prepare, as the validation does.
    /// </summary>
    /// <returns>The request unchanged and no node record by default.</returns>
    Task<HeavyToolSubmission> PrepareSubmitAsync(HeavyToolRequest request, IHeavyToolValidationContext ctx,
        CancellationToken ct) => Task.FromResult(new HeavyToolSubmission(request));

    /// <summary>Validates the request. Must not mutate state; tolerates double invocation.</summary>
    Task ValidateAsync(HeavyToolRequest request, IHeavyToolValidationContext ctx, CancellationToken ct);

    /// <summary>Cheap (O(ms)) plan: output-size estimate, quota key and artifact descriptor.</summary>
    HeavyToolPlan Plan(HeavyToolRequest request, IHeavyToolValidationContext ctx);

    /// <summary>
    /// Executes the tool. Returns the produced artifact, or null for tools with
    /// <see cref="ProducesArtifact"/> = false. Must honor cancellation.
    /// </summary>
    Task<HeavyToolArtifact?> ExecuteAsync(
        HeavyToolRequest request,
        IHeavyToolExecutionContext ctx,
        IProgress<HeavyToolProgress> progress,
        CancellationToken ct);
}
