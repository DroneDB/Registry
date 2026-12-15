using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that saves the points of a point cloud that clip volumes select as a new LAZ file of the dataset
/// (<c>DDBClipPointCloud</c>): the file at <c>output</c> is indexed and its build is queued as a child of the task. The
/// source is never modified. The runner checks it as it checks any tool that adds a file: the output is not an input, no
/// other active task writes it, the owner of the organization has storage left (<see cref="AddsDatasetFiles"/>), and an
/// existing output is replaced only with <c>overwrite</c> (409 otherwise). Only the storage quota limits the clip file: libddb
/// gets the bytes the owner can still store, read when the task starts to write, plus the indexed size of the file it
/// replaces; the export limit of a download does not apply. A failed or cancelled task leaves no file and no folder it
/// created, and a file it replaces is as it was (libddb replaces it in one rename, once the clip is complete).
/// </summary>
public sealed class PointCloudClipTool(DatasetPathPolicy paths, TaskFileIndexer indexer, IFileSystem fs)
    : PointCloudClipToolBase<PointCloudClipTool.Parameters>(paths)
{
    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null); the volumes are <see cref="ClipVolumes"/>.</summary>
    public sealed record Parameters(string? Path, string? Output, bool? Overwrite);

    protected override Parameters ReadParams(ToolParameters p) => new(p.Text("path"), p.Text("output"), p.Flag("overwrite"));

    protected override string? PathOf(Parameters p) => p.Path;

    private static readonly JsonDocument Schema = SchemaOf(["keep", "boxes", "output"],
        """
        "output": { "type": "string", "description": "Dataset path of the clip file: it ends in .laz and not in .copc.laz." },
        "overwrite": { "type": "boolean", "default": false,
                       "description": "Replace the clip file when it exists (without it, an existing file is refused with 409)." }
        """);

    public override string Id => "pointcloud-clip";
    public override string Version => "1";
    public override string Title => "Clip point cloud into the dataset";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;

    /// <summary>The clip file is a new file of the dataset, as an upload.</summary>
    public override PermissionAction? SubmitAction => PermissionMatrix.EntryUpload;

    public override bool ProducesArtifact => false;

    /// <inheritdoc />
    public override bool AddsDatasetFiles => true;

    public override JsonDocument InputSchema => Schema;

    protected override Task ValidateAsync(HeavyToolRequest request, Parameters p, IHeavyToolValidationContext ctx,
        CancellationToken ct)
    {
        ValidateSource(request, p, ctx);

        DatasetOutputWrite.CheckAtSubmit(ctx, fs, OutputOf(p), Overwrite(p));

        return Task.CompletedTask;
    }

    // An absent overwrite is false: the tool is new, no queued task predates the rule
    private static bool Overwrite(Parameters p) => p.Overwrite ?? false;

    /// <summary>The normalized dataset path of the clip file.</summary>
    /// <exception cref="InvalidFieldException">There is none, it is not a dataset path, or it does not end in <c>.laz</c>
    /// (or ends in <c>.copc.laz</c>, which libddb reads as a COPC: the clip is not one).</exception>
    private string OutputOf(Parameters p)
    {
        if (string.IsNullOrWhiteSpace(p.Output))
            throw new InvalidFieldException("output", "The 'output' path of the clip file is required.");

        string output;
        try
        {
            output = Paths.Normalize(p.Output, "output");
        }
        catch (InvalidDatasetPathException ex)
        {
            throw new InvalidFieldException("output", ex.Message);
        }

        if (!output.EndsWith(LazExtension, StringComparison.OrdinalIgnoreCase) || UserContentPolicy.IsCopcFile(output))
            throw new InvalidFieldException("output", "The 'output' must be a .laz file that does not end in .copc.laz.");

        return output;
    }

    protected override IReadOnlyList<string> OutputPaths(Parameters p) => [OutputOf(p)];

    protected override string? Label(Parameters p) => "→ " + OutputOf(p);

    // The size is known only while libddb writes the file: no estimate at the submit
    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters p, IHeavyToolValidationContext ctx) =>
        new(null, QuotaKey: Id, DefaultFileName: null, ContentType: null);

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(HeavyToolRequest request, Parameters p,
        IHeavyToolExecutionContext ctx, IProgress<HeavyToolProgress> progress, CancellationToken ct)
    {
        // Validated at submit; read again on the worker
        var source = SourceOf(request);
        var volumes = VolumesOf(request);
        var outputPath = OutputOf(p);

        // libddb replaces the file in one rename once the clip is complete: a failed or cancelled clip leaves it as it
        // was. Once the call returns the file is replaced: a replace is indexed whatever a cancel says, and the cancel is
        // honoured once it is indexed
        var output = await DatasetOutputWrite.RunAsync(ctx, fs, new DatasetOutputRequest(outputPath, Overwrite(p)),
            // What the owner can still store (plus what the file it replaces counts for already: only the growth counts),
            // read now that the task starts to write, never a value kept from the submit. None left is the 507; without a
            // storage quota nothing limits the clip
            (target, token) => WorkerStorageQuota.CapAsync(ctx.Storage, request.OrgSlug, archiveCapBytes: 0,
                () => target.ReplacedBytes, token),
            (target, quota, token) => ClipAsync(ctx, source, target.FullPath, volumes, target.Replacing,
                quota.MaxBytes > 0 ? quota.MaxBytes : null,
                () => quota.Message is null ? new QuotaExceededException() : new QuotaExceededException(quota.Message),
                progress, token),
            progress, ct);

        // Index the clip file, queue its build as a child of this task (a build task under its own name), invalidate the
        // caches
        progress.Report(new HeavyToolProgress(-1, "indexing", LogChunk: "Indexing the clip file"));
        await indexer.IndexAsync(new TaskFiles(ctx.Ddb, ctx.Dataset, request.OrgSlug, request.DsSlug, [output.Path],
            ctx.BuildQueue, ctx.TaskId, "clip file"), progress, output.IndexToken(ct));

        // A cancel that came while a replace ran stops the task now that the entry describes the file
        ct.ThrowIfCancellationRequested();

        progress.Report(new HeavyToolProgress(1, "done", LogChunk: $"Clip file: {output.Path}"));
        return null;
    }
}
