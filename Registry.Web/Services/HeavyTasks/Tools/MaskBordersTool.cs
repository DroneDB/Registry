using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Tools;

/// <summary>
/// Native tool that makes the black (or white) border pixels of a georaster transparent and writes the result as a new
/// COG next to the source, <c>&lt;name&gt;_masked.tif</c>. The source is never modified. The output is
/// indexed and its build is queued as a child of the task (its own task row, under its own name); the heavy-task checks
/// of the runner apply to it as to any tool: the output is not an input, no other active task writes it, the owner of
/// the organization has storage left (<see cref="AddsDatasetFiles"/>). An existing output is replaced only
/// with <c>overwrite</c> (409 otherwise), and it is written as <see cref="DatasetOutputWrite"/> writes any tool output. <c>POST …/mask-borders</c> keeps working for existing clients.
/// </summary>
public sealed class MaskBordersTool(DatasetPathPolicy paths, TaskFileIndexer indexer, IFileSystem fs)
    : HeavyToolBase<MaskBordersTool.Parameters>
{
    /// <summary>The tool's parameters as the request carries them (absent or ill-typed: null).</summary>
    public sealed record Parameters(string? Path, long? Near, bool? White, bool? Overwrite);

    /// <summary>The tool id (<see cref="HeavyToolIds.MaskBorders"/>).</summary>
    public const string ToolId = HeavyToolIds.MaskBorders;

    /// <summary>The default pixel distance from black (or white) that counts as border.</summary>
    public const int DefaultNear = 15;

    private const int MaxNear = 255;

    /// <summary>The mask sidecar GDAL writes next to a raster (<c>&lt;output&gt;.msk</c>).</summary>
    public const string MaskSidecarExtension = ".msk";

    protected override Parameters ReadParams(ToolParameters p) => new(
        p.Text("path"),
        p.WholeNumber("near"),
        p.Flag("white"),
        p.Flag("overwrite"));

    private static readonly JsonDocument Schema = JsonDocument.Parse(
        """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["path"],
          "properties": {
            "path":      { "type": "string", "description": "Dataset-relative path of the georaster whose borders are masked." },
            "near":      { "type": "integer", "minimum": 0, "maximum": 255, "default": 15,
                           "description": "How far from black (or white) a pixel can be and still count as border (0-255)." },
            "white":     { "type": "boolean", "default": false,
                           "description": "Mask the white border instead of the black one." },
            "overwrite": { "type": "boolean", "default": false,
                           "description": "Replace the masked copy when it exists (without it, an existing copy is refused with 409)." }
          },
          "additionalProperties": false
        }
        """);

    public override string Id => ToolId;
    public override string Version => "1";
    public override string Title => "Mask Borders";
    public override HeavyToolPermission RequiredAccess => HeavyToolPermission.Write;
    public override bool ProducesArtifact => false;
    public override bool RunsNativeBuild => true;

    /// <inheritdoc />
    public override bool AddsDatasetFiles => true;
    public override JsonDocument InputSchema => Schema;

    /// <summary>
    /// The masked copy of the normalized dataset path <paramref name="path"/>: <c>&lt;name&gt;_masked.tif</c> in the same
    /// folder (the one rule of this tool and of the <c>mask-borders</c> endpoint).
    /// </summary>
    public static string MaskedOutputPath(string path)
    {
        var fileName = System.IO.Path.GetFileNameWithoutExtension(path) + "_masked.tif";
        var slash = path.LastIndexOf('/');
        return slash < 0 ? fileName : path[..(slash + 1)] + fileName;
    }

    protected override Task ValidateAsync(HeavyToolRequest request, Parameters args,
        IHeavyToolValidationContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(args.Path))
            throw new ArgumentException("path is required.");
        Near(args);

        var path = paths.Normalize(args.Path, "path");
        var entry = DatasetEntryLookup.Require(ctx.Ddb, path);
        if (entry.Type != EntryType.GeoRaster)
            throw new BadRequestException($"Entry '{path}' is not a georaster");

        DatasetOutputWrite.CheckAtSubmit(ctx, fs, MaskedOutputPath(path), Overwrite(args));

        return Task.CompletedTask;
    }

    // An absent overwrite is false: the tool is new, no queued task predates the rule
    private static bool Overwrite(Parameters args) => args.Overwrite ?? false;

    private static int Near(Parameters args)
    {
        var near = args.Near ?? DefaultNear;
        if (near is < 0 or > MaxNear)
            throw new ArgumentException($"near must be between 0 and {MaxNear}.");
        return (int)near;
    }

    protected override IReadOnlyList<string> InputPaths(Parameters p) =>
        string.IsNullOrWhiteSpace(p.Path) ? [] : [paths.Normalize(p.Path, "path")];

    protected override IReadOnlyList<string> OutputPaths(Parameters p) =>
        string.IsNullOrWhiteSpace(p.Path) ? [] : [MaskedOutputPath(paths.Normalize(p.Path, "path"))];

    protected override string? Label(Parameters p) =>
        string.IsNullOrWhiteSpace(p.Path) ? null : "→ " + MaskedOutputPath(paths.Normalize(p.Path, "path"));

    protected override HeavyToolPlan Plan(HeavyToolRequest request, Parameters args, IHeavyToolValidationContext ctx)
    {
        // The masked copy is a COG of about the size of the source: best-effort estimate
        long? estimate = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(args.Path) && ctx.Ddb.GetEntry(paths.Normalize(args.Path, "path")) is { Size: > 0 } entry)
                estimate = entry.Size;
        }
        catch
        {
            // best-effort estimate
        }

        return new HeavyToolPlan(estimate, QuotaKey: ToolId,
            DefaultFileName: null, ContentType: null, ReplacedBytes: ReplacedBytesAtSubmit(args, ctx));
    }

    // Of the estimate, what the owner's use counts already for the file the output replaces
    private long ReplacedBytesAtSubmit(Parameters args, IHeavyToolValidationContext ctx) =>
        OutputPaths(args) is [var output] ? DatasetOutputWrite.ReplacedBytesAtSubmit(ctx, output, Overwrite(args)) : 0;

    protected override async Task<HeavyToolArtifact?> ExecuteAsync(
        HeavyToolRequest request,
        Parameters args,
        IHeavyToolExecutionContext ctx,
        IProgress<HeavyToolProgress> progress,
        CancellationToken ct)
    {
        // Validated at submit; normalized again on the worker
        var sourcePath = paths.Normalize(args.Path, "path");
        var near = Near(args);
        var white = args.White ?? false;
        var outputPath = MaskedOutputPath(sourcePath);

        // libddb replaces an existing output only when asked (DDBMaskBordersEx), once the mask is complete: a failed run
        // leaves it as it was. Its mask cannot be cancelled: a replace is indexed whatever a cancel says, and the cancel is
        // honoured once it is indexed
        var output = await DatasetOutputWrite.RunAsync(ctx, fs,
            new DatasetOutputRequest(outputPath, Overwrite(args))
            {
                Started = resolved => new HeavyToolProgress(-1, "masking",
                    LogChunk: $"Masking the borders of '{sourcePath}' → '{resolved}'"),
                CompanionSuffixes = [MaskSidecarExtension]
            },
            async (target, token) =>
            {
                await Task.Run(() => ctx.Ddb.MaskBorders(sourcePath, target.Path, near, white, overwrite: target.Replacing),
                    token);

                // The owner of the organization must have room for the growth of the output and its sidecar: the task
                // fails with the 507 text. An output that replaced a file is never deleted: it stays, and it is indexed
                // so that the entry describes the file
                await WorkerStorageQuota.EnsureToolOutputFitsAsync(ctx, request.OrgSlug, target.Path,
                    [target.FullPath, target.FullPath + MaskSidecarExtension], target.ReplacedBytes, target.Replacing,
                    progress, target.AfterWrite(token));
            }, progress, ct);

        // Index the masked copy, queue its build as a child of this task (a build task under its own name), invalidate
        // the caches
        progress.Report(new HeavyToolProgress(-1, "indexing", LogChunk: "Indexing the masked file"));
        await indexer.IndexAsync(new TaskFiles(ctx.Ddb, ctx.Dataset, request.OrgSlug, request.DsSlug, [output.Path],
            ctx.BuildQueue, ctx.TaskId, "masked file"), progress, output.IndexToken(ct));

        // A cancel that came while a replace ran stops the task now that the entry describes the file
        ct.ThrowIfCancellationRequested();

        progress.Report(new HeavyToolProgress(1, "done", LogChunk: $"Masked file: {output.Path}"));
        return null;
    }
}
